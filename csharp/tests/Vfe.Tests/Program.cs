using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using RailwayForge;
using Vfe.Diagnostics;
using Vfe.Numeric;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;
using Vfe.Uhdm;

string UpstreamSlang = Environment.GetEnvironmentVariable("SLANG_UPSTREAM_BIN")
    ?? "/home/antigravity/upstream-slang/build/bin/slang";

int passed = 0, failed = 0;

void RunTest(string name, Action body)
{
    try
    {
        body();
        Console.WriteLine($"  [PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"  [FAIL] {name}: {ex.Message}");
        failed++;
    }
}

static void AssertTrue(bool cond, string msg = "assertion failed")
{
    if (!cond) throw new Exception(msg);
}

// Legal constraints outside the specialized forms go to the general solver.
static void AssertGeneral(string source, string? what = null)
{
    var result = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source, "general.sv")], new ElaborationOptions { TopModule = "t" });
    if (!result.TryGetValue(out var db, out var error)) throw new Exception($"refused {what ?? source}: {error?.Message}");
    AssertTrue(UhdmDatabase.Load(db.ToPackedBytes()).GetFactory(UhdmObjectType.ClassDefn)
        .Any(cls => cls.GetFieldList("Attributes").Any(tag => tag.Name == "vfe.general_draw.1")), "no general draw for " + (what ?? source));
}

static void AssertEq<T>(T actual, T expected, string? msg = null)
{
    if (!EqualityComparer<T>.Default.Equals(actual, expected))
        throw new Exception(msg ?? $"expected '{expected}', got '{actual}'");
}

static (List<Token> Tokens, DiagnosticCollection Diags) LexText(string src, LexerOptions? opts = null)
{
    var diags = new DiagnosticCollection();
    var lexer = new Lexer(new BufferID(1), src, diags, opts);
    List<Token> tokens = [];
    while (true)
    {
        var tok = lexer.Lex();
        tokens.Add(tok);
        if (tok.Kind == TokenKind.EndOfFile) break;
    }
    return (tokens, diags);
}

static (List<string> Tokens, DiagnosticCollection Diags) PreprocessTokens(string src)
{
    var sm = new SourceManager();
    var buf = sm.AssignText(src);
    var diags = new DiagnosticCollection();
    var pp = new Preprocessor(sm, diags);
    pp.PushSource(buf);
    List<string> outTokens = [];
    while (true)
    {
        var tok = pp.Next();
        if (tok.Kind == TokenKind.EndOfFile) break;
        outTokens.Add(tok.RawText);
    }
    return (outTokens, diags);
}

static SyntaxTree ParseOk(string src)
{
    var tree = SyntaxTree.FromText(src);
    AssertTrue(tree.Diagnostics.Count == 0, $"unexpected diagnostics:\n{tree.FormatDiagnostics()}");
    string rt = tree.ToSourceString();
    if (rt != src)
    {
        var a = src.Split('\n');
        var b = rt.Split('\n');
        for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            string sa = i < a.Length ? a[i] : "<EOF>";
            string sb = i < b.Length ? b[i] : "<EOF>";
            if (sa != sb)
                throw new Exception($"lossless CST roundtrip mismatch at line {i + 1}:\n  expected: {sa}\n  actual  : {sb}");
        }
        throw new Exception("lossless CST roundtrip mismatch");
    }
    return tree;
}

static string CanonicalJson(string raw, bool extractFirstSyntaxTree)
{
    var node = JsonNode.Parse(raw) ?? throw new Exception("invalid JSON");
    if (extractFirstSyntaxTree)
        node = node["syntaxTrees"]?[0] ?? throw new Exception("missing syntaxTrees[0]");
    return node.ToJsonString(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}

static string RunUpstreamCstJson(string oracle, string src, string mode = "full")
{
    using var proc = new Process
    {
        StartInfo = new ProcessStartInfo
        {
            FileName = oracle,
            ArgumentList = { "--parse-only", "--cst-json", "-", "--cst-json-mode", mode, "-" },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        },
    };
    proc.Start();
    proc.StandardInput.Write(src);
    proc.StandardInput.Close();
    string stdout = proc.StandardOutput.ReadToEnd();
    string stderr = proc.StandardError.ReadToEnd();
    proc.WaitForExit();
    if (proc.ExitCode != 0)
        throw new Exception($"upstream C++ slang failed (exit {proc.ExitCode}): {stderr}");
    return CanonicalJson(stdout, extractFirstSyntaxTree: true);
}

void AssertCstParity(string name, string src)
{
    var tree = ParseOk(src);
    string csJson = CanonicalJson(tree.ToCstJson(CstJsonMode.Full, pretty: false), extractFirstSyntaxTree: false);

    if (!File.Exists(UpstreamSlang))
        return;

    string cppJson = RunUpstreamCstJson(UpstreamSlang, src, "full");
    if (cppJson != csJson)
    {
        var cppLines = cppJson.Split('\n');
        var csLines = csJson.Split('\n');
        int maxLines = Math.Max(cppLines.Length, csLines.Length);
        for (int i = 0; i < maxLines; i++)
        {
            string cl = i < cppLines.Length ? cppLines[i] : "<EOF>";
            string rl = i < csLines.Length ? csLines[i] : "<EOF>";
            if (cl != rl)
            {
                throw new Exception($"CST JSON mismatch for '{name}' at line {i + 1}:\n  C++: {cl}\n  C# : {rl}");
            }
        }
        throw new Exception($"CST JSON mismatch for '{name}'");
    }
}

// =====================================================================});

// 1. Lexer Unit Tests
// =====================================================================});

Console.WriteLine("Running Lexer tests...");

RunTest("lexer_punctuation_and_operators", () =>
{
    const string src = "' '{ { } [ ] ( ) ; : := :/ :: , . / * ** *> + ++ +: +/- +%- - -- -: -> ->> ~ ~& ~| ~^ $ ? # ## #-# #=# ^ ^~ = == ==? === => += -= /= *= &= |= %= ^= <<= <<<= >>= >>>= << >> <<< >>> ! != !=? !== % < <= <-> > >= | || |-> |=> @ @@ & && &&&";
    var (tokens, diags) = LexText(src);
    AssertEq(diags.Count, 0);

    TokenKind[] expected =
    [
        TokenKind.Apostrophe, TokenKind.ApostropheOpenBrace, TokenKind.OpenBrace, TokenKind.CloseBrace,
        TokenKind.OpenBracket, TokenKind.CloseBracket, TokenKind.OpenParenthesis, TokenKind.CloseParenthesis,
        TokenKind.Semicolon, TokenKind.Colon, TokenKind.ColonEquals, TokenKind.ColonSlash, TokenKind.DoubleColon,
        TokenKind.Comma, TokenKind.Dot, TokenKind.Slash, TokenKind.Star, TokenKind.DoubleStar, TokenKind.StarArrow,
        TokenKind.Plus, TokenKind.DoublePlus, TokenKind.PlusColon, TokenKind.PlusDivMinus, TokenKind.PlusModMinus,
        TokenKind.Minus, TokenKind.DoubleMinus, TokenKind.MinusColon, TokenKind.MinusArrow, TokenKind.MinusDoubleArrow,
        TokenKind.Tilde, TokenKind.TildeAnd, TokenKind.TildeOr, TokenKind.TildeXor,
        TokenKind.Dollar, TokenKind.Question, TokenKind.Hash, TokenKind.DoubleHash, TokenKind.HashMinusHash, TokenKind.HashEqualsHash,
        TokenKind.Xor, TokenKind.XorTilde, TokenKind.Equals, TokenKind.DoubleEquals, TokenKind.DoubleEqualsQuestion,
        TokenKind.TripleEquals, TokenKind.EqualsArrow,
        TokenKind.PlusEqual, TokenKind.MinusEqual, TokenKind.SlashEqual, TokenKind.StarEqual,
        TokenKind.AndEqual, TokenKind.OrEqual, TokenKind.PercentEqual, TokenKind.XorEqual,
        TokenKind.LeftShiftEqual, TokenKind.TripleLeftShiftEqual, TokenKind.RightShiftEqual, TokenKind.TripleRightShiftEqual,
        TokenKind.LeftShift, TokenKind.RightShift, TokenKind.TripleLeftShift, TokenKind.TripleRightShift,
        TokenKind.Exclamation, TokenKind.ExclamationEquals, TokenKind.ExclamationEqualsQuestion, TokenKind.ExclamationDoubleEquals,
        TokenKind.Percent, TokenKind.LessThan, TokenKind.LessThanEquals, TokenKind.LessThanMinusArrow,
        TokenKind.GreaterThan, TokenKind.GreaterThanEquals,
        TokenKind.Or, TokenKind.DoubleOr, TokenKind.OrMinusArrow, TokenKind.OrEqualsArrow,
        TokenKind.At, TokenKind.DoubleAt, TokenKind.And, TokenKind.DoubleAnd, TokenKind.TripleAnd,
        TokenKind.EndOfFile,
    ];
    AssertEq(tokens.Count, expected.Length);
    for (int i = 0; i < expected.Length; i++)
        AssertEq(tokens[i].Kind, expected[i], $"token[{i}] expected {expected[i]}, got {tokens[i].Kind}");
});

RunTest("lexer_colon_before_comment_not_colon_slash", () =>
{
    var (tokens, diags) = LexText("foo:// comment\nbar:/* block */baz");
    AssertEq(diags.Count, 0);
    AssertEq(tokens[0].Kind, TokenKind.Identifier);
    AssertEq(tokens[1].Kind, TokenKind.Colon);
    AssertEq(tokens[2].Kind, TokenKind.Identifier);
    AssertEq(tokens[3].Kind, TokenKind.Colon);
    AssertEq(tokens[4].Kind, TokenKind.Identifier);
});

RunTest("lexer_numeric_and_time_literals", () =>
{
    var (tokens, diags) = LexText("42 1_000_000 3.14 2.5e-3 10ns 1.5ps 1step '0 '1 'x 'z 'h 'sb");
    AssertEq(diags.Count, 0);
    AssertEq(tokens[0].Kind, TokenKind.IntegerLiteral);
    AssertEq(tokens[0].IntValue?.AsUInt64(), 42UL);
    AssertEq(tokens[1].IntValue?.AsUInt64(), 1_000_000UL);
    AssertEq(tokens[2].Kind, TokenKind.RealLiteral);
    AssertTrue(Math.Abs(tokens[2].RealValue!.Value - 3.14) < 1e-12);
    AssertEq(tokens[3].Kind, TokenKind.RealLiteral);
    AssertTrue(Math.Abs(tokens[3].RealValue!.Value - 0.0025) < 1e-12);
    AssertEq(tokens[4].Kind, TokenKind.TimeLiteral);
    AssertTrue(tokens[4].Value is TimeTokenValue { Value: 10.0, Unit: TimeUnit.Nanoseconds });
    AssertEq(tokens[5].Kind, TokenKind.TimeLiteral);
    AssertTrue(tokens[5].Value is TimeTokenValue { Value: 1.5, Unit: TimeUnit.Picoseconds });
    AssertEq(tokens[6].Kind, TokenKind.OneStep);
    AssertEq(tokens[7].BitValue, Logic.Zero);
    AssertEq(tokens[8].BitValue, Logic.One);
    AssertEq(tokens[9].BitValue, Logic.X);
    AssertEq(tokens[10].BitValue, Logic.Z);
    AssertEq(tokens[11].Kind, TokenKind.IntegerBase);
    AssertEq(tokens[12].Kind, TokenKind.IntegerBase);
    AssertTrue(tokens[12].NumericFlags.IsSigned);
});

RunTest("lexer_string_literals_and_escapes", () =>
{
    var (tokens, diags) = LexText("\"hello\\n\\t\\\\\\\"\\x41\\101\" \"line1\\\nline2\"");
    AssertEq(diags.Count, 0);
    AssertEq(tokens[0].Kind, TokenKind.StringLiteral);
    AssertEq(tokens[0].ValueText, "hello\n\t\\\"AA");
    AssertEq(tokens[1].ValueText, "line1line2");
});

RunTest("lexer_sv2023_triple_quoted_strings", () =>
{
    var diags = new DiagnosticCollection();
    var opts = new LexerOptions { LanguageVersion = LanguageVersion.V1800_2023 };
    var lexer = new Lexer(new BufferID(1), "\"\"\"hello\n\"world\"\n\"\"\"", diags, opts);
    var tok = lexer.Lex();
    AssertEq(diags.Count, 0);
    AssertEq(tok.Kind, TokenKind.StringLiteral);
    AssertEq(tok.ValueText, "hello\n\"world\"\n");
});

RunTest("lexer_escaped_and_system_identifiers", () =>
{
    var (tokens, diags) = LexText(@"\busa+index \module $display $unit $root");
    AssertEq(diags.Count, 0);
    AssertEq(tokens[0].Kind, TokenKind.Identifier);
    AssertEq(tokens[0].RawText, @"\busa+index");
    AssertEq(tokens[0].ValueText, "busa+index");
    AssertEq(tokens[1].Kind, TokenKind.Identifier);
    AssertEq(tokens[1].ValueText, "module");
    AssertEq(tokens[2].Kind, TokenKind.SystemIdentifier);
    AssertEq(tokens[3].Kind, TokenKind.UnitSystemName);
    AssertEq(tokens[4].Kind, TokenKind.RootSystemName);
});

RunTest("lexer_keyword_versions", () =>
{
    var diags = new DiagnosticCollection();
    var lexer = new Lexer(new BufferID(1), "logic nettype module", diags);
    AssertEq(lexer.Lex(KeywordVersion.V1364_1995).Kind, TokenKind.Identifier);
    AssertEq(lexer.Lex(KeywordVersion.V1800_2005).Kind, TokenKind.Identifier);
    AssertEq(lexer.Lex(KeywordVersion.V1364_1995).Kind, TokenKind.ModuleKeyword);
});

RunTest("lexer_trivia_and_unterminated_comment", () =>
{
    var (tokens, diags) = LexText("  // hello\n/* block */ foo");
    AssertEq(diags.Count, 0);
    AssertEq(tokens[0].Kind, TokenKind.Identifier);
    TriviaKind[] expected = [TriviaKind.Whitespace, TriviaKind.LineComment, TriviaKind.EndOfLine, TriviaKind.BlockComment, TriviaKind.Whitespace];
    AssertEq(tokens[0].TriviaList.Length, expected.Length);
    for (int i = 0; i < expected.Length; i++)
        AssertEq(tokens[0].TriviaList[i].Kind, expected[i]);

    var (_, errDiags) = LexText("/* unterminated");
    AssertTrue(errDiags.Items.Any(static d => d.Code == DiagCode.UnterminatedBlockComment));
});

// =====================================================================});

// 2. Preprocessor Unit Tests
// =====================================================================});

Console.WriteLine("Running Preprocessor tests...");

RunTest("pp_object_and_function_macros", () =>
{
    const string src = """
        `define WIDTH 8
        `define ADD(a, b = 1) ((a) + (b))
        logic [`WIDTH-1:0] x = `ADD(3, 4);
        logic [`WIDTH-1:0] y = `ADD(5);
        """;
    var (toks, diags) = PreprocessTokens(src);
    AssertEq(diags.Count, 0);
    string joined = string.Join(' ', toks);
    AssertTrue(joined.Contains("logic [ 8 - 1 : 0 ] x = ( ( 3 ) + ( 4 ) ) ;"), $"got: {joined}");
    AssertTrue(joined.Contains("logic [ 8 - 1 : 0 ] y = ( ( 5 ) + ( 1 ) ) ;"), $"got: {joined}");
});

RunTest("pp_token_pasting_and_stringification", () =>
{
    const string src = """
        `define CAT(a, b) a``b
        `define STR(x) `"hello x`"
        int `CAT(foo_, bar) = 1;
        string s = `STR(world);
        """;
    var (toks, diags) = PreprocessTokens(src);
    AssertEq(diags.Count, 0);
    string joined = string.Join(' ', toks);
    AssertTrue(joined.Contains("int foo_bar = 1 ;"), $"got: {joined}");
    AssertTrue(joined.Contains("string s = \"hello world\" ;"), $"got: {joined}");
});

RunTest("pp_ifdef_elsif_else_endif_and_boolean_expr", () =>
{
    const string src = """
        `define A
        `ifdef A
          int a_val;
        `else
          int bad_val;
        `endif

        `ifndef B
          int b_missing;
        `endif

        `ifdef (A && !B)
          int sv2023_ok;
        `elsif A
          int unreachable;
        `endif
        """;
    var (toks, diags) = PreprocessTokens(src);
    AssertEq(diags.Count, 0);
    string joined = string.Join(' ', toks);
    AssertTrue(joined.Contains("int a_val ;"));
    AssertTrue(!joined.Contains("bad_val"));
    AssertTrue(joined.Contains("int b_missing ;"));
    AssertTrue(joined.Contains("int sv2023_ok ;"));
    AssertTrue(!joined.Contains("unreachable"));
});

RunTest("pp_undef_and_undefineall", () =>
{
    const string src = """
        `define FOO 1
        `undef FOO
        `ifdef FOO
          int bad;
        `else
          int good;
        `endif
        `define BAR 2
        `undefineall
        `ifdef BAR
          int bad2;
        `else
          int good2;
        `endif
        """;
    var (toks, diags) = PreprocessTokens(src);
    AssertEq(diags.Count, 0);
    string joined = string.Join(' ', toks);
    AssertTrue(joined.Contains("int good ;"));
    AssertTrue(joined.Contains("int good2 ;"));
    AssertTrue(!joined.Contains("bad"));
});

RunTest("pp_include_files", () =>
{
    string dir = Path.Combine(Path.GetTempPath(), $"vfe_cs_inc_{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    try
    {
        File.WriteAllText(Path.Combine(dir, "defs.svh"), "`define MAGIC 42\nparameter int P = `MAGIC;\n");
        string top = Path.Combine(dir, "top.sv");
        File.WriteAllText(top, "module m;\n`include \"defs.svh\"\nendmodule\n");

        var sm = new SourceManager();
        sm.AddUserDirectory(dir);
        var tree = SyntaxTree.FromFile(top, sm);
        AssertEq(tree.Diagnostics.Count, 0, tree.FormatDiagnostics());
        string json = tree.ToCstJson(CstJsonMode.Full, pretty: false);
        AssertTrue(json.Contains("IncludeDirective"));
        AssertTrue(json.Contains("\"fromExpansion\":true"));
    }
    finally
    {
        Directory.Delete(dir, recursive: true);
    }
});

RunTest("pp_begin_keywords_timescale_default_nettype", () =>
{
    const string src = """
        `timescale 1ns / 1ps
        `default_nettype none
        `begin_keywords "1364-1995"
        module m;
          wire logic;
        endmodule
        `end_keywords
        `default_nettype wire
        """;
    var tree = SyntaxTree.FromText(src, "test.sv", ParseOptions.WithLanguageVersion(LanguageVersion.V1800_2017));
    AssertEq(tree.Diagnostics.Count, 0, tree.FormatDiagnostics());
    AssertTrue(tree.Metadata.DefaultTimeScale is not null);
    AssertEq(tree.Metadata.DefaultNetType, TokenKind.WireKeyword);
});

RunTest("pp_recursive_macro_guard", () =>
{
    const string src = "`define LOOP `LOOP\nint x = `LOOP;\n";
    var (_, diags) = PreprocessTokens(src);
    AssertTrue(diags.Items.Any(static d => d.Code == DiagCode.RecursiveMacro));
});

RunTest("pp_intrinsic_file_and_line_macros", () =>
{
    var (toks, diags) = PreprocessTokens("string f = `__FILE__;\nint l = `__LINE__;\n");
    AssertEq(diags.Count, 0);
    AssertTrue(toks.Contains("\"<source>\""));
    AssertTrue(toks.Contains("2"));
});

RunTest("pp_ieee1800_22_5_1_macros_and_directives", () =>
{
    // 1. Nested same-macro args, TOP, unused unknown macro arg, token-pasted macro repetition,
    //    `define/`ifdef inside macro bodies + trailing \ before blank line, `define Q `endif
    //    inside skipped `ifdef, and // comment \ continuation + lossless roundtrip!
    const string src = """
        `define FOO(x) ((x) + 1)
        `define TOP(a, b) ((a) + (b))
        `define UNUSED(x) 7
        `define FUNC(n) n
        `define REPEAT_1(x) x
        `define REPEAT_2(x) x, `REPEAT_1(x)
        `define REPEAT_3(x) x, `REPEAT_2(x)
        `define REPEAT_4(x) x, `REPEAT_3(x)
        `define REPEAT(n, x) `REPEAT_``n(x)
        `define VAL 99
        `define FROB(asdf) `asdf
        `define MAKE_MACRO \
        `define INNER_VAL 123 \

        `define COND_BODY \
        `ifdef INNER_VAL \
          int cond_ok = `INNER_VAL; \
        `else \
          int cond_bad = 0; \
        `endif
        `define LINE_COMMENT_CONT 10 + // comment \
          20
        `ifdef NEVER_DEFINED_XYZ
          `define Q `endif
          int skipped_bad = 1;
        `endif
        module m_pp;
          int a = `FOO(`FOO(3));
          int b = `TOP(`TOP(10, 1), `TOP(42, 2));
          int c = `UNUSED(`BAZ);
          string arr[4] = '{`REPEAT(`FUNC(4), "hello")};
          int d = `FROB(VAL);
          `MAKE_MACRO
          `COND_BODY
          int f = `LINE_COMMENT_CONT;
        endmodule

        """;

    var (toks, diags) = PreprocessTokens(src);
    AssertEq(diags.Count, 0);
    string joined = string.Join(' ', toks);
    AssertTrue(joined.Contains("int a = ( ( ( ( 3 ) + 1 ) ) + 1 ) ;"), $"nested FOO mismatch: {joined}");
    AssertTrue(joined.Contains("int b = ( ( ( ( 10 ) + ( 1 ) ) ) + ( ( ( 42 ) + ( 2 ) ) ) ) ;"), $"TOP mismatch: {joined}");
    AssertTrue(joined.Contains("int c = 7 ;"), $"unused unknown arg mismatch: {joined}");
    AssertTrue(joined.Contains("\"hello\" , \"hello\" , \"hello\" , \"hello\""), $"REPEAT mismatch: {joined}");
    AssertTrue(joined.Contains("int d = 99 ;"), $"FROB(VAL) mismatch: {joined}");
    AssertTrue(joined.Contains("int cond_ok = 123 ;"), $"COND_BODY mismatch: {joined}");
    AssertTrue(!joined.Contains("cond_bad"), $"unexpected cond_bad: {joined}");
    AssertTrue(!joined.Contains("skipped_bad"), $"unexpected skipped_bad: {joined}");
    AssertTrue(joined.Contains("int f = 10 + 20 ;"), $"line comment cont mismatch: {joined}");

    // Verify lossless CST parse and exact ToSourceString() roundtrip
    var tree = ParseOk(src);
    AssertEq(tree.ToSourceString(), src);

    // 2. Directive substitution `FROB(define)
    const string frobDefSrc = """
        `define FROB(asdf) `asdf
        `FROB(define) DYN_DEF 55
        int e = `DYN_DEF;
        """;
    var (frobToks, frobDiags) = PreprocessTokens(frobDefSrc);
    AssertEq(frobDiags.Count, 0);
    AssertTrue(string.Join(' ', frobToks).Contains("int e = 55 ;"), $"FROB(define) mismatch: {string.Join(' ', frobToks)}");
});

// =====================================================================});

// 3. Parser Unit Tests
// =====================================================================});

Console.WriteLine("Running Parser tests...");

RunTest("parser_expression_precedence_and_literals", () =>
{
    var t1 = SyntaxTree.ParseExpression("a + b * c ** 2");
    AssertEq(t1.Diagnostics.Count, 0);
    AssertEq(t1.Root.Kind, SyntaxKind.AddExpression);

    var t2 = SyntaxTree.ParseExpression("8'h1e+2");
    AssertEq(t2.Diagnostics.Count, 0, t2.FormatDiagnostics());
    AssertEq(t2.Root.Kind, SyntaxKind.AddExpression);
    AssertTrue(t2.Root is BinaryExpressionSyntax { Left.Kind: SyntaxKind.IntegerVectorExpression, Right.Kind: SyntaxKind.IntegerLiteralExpression });

    AssertEq(SyntaxTree.ParseExpression("a ? b : c ? d : e").Root.Kind, SyntaxKind.ConditionalExpression);
    AssertEq(SyntaxTree.ParseExpression("x inside {1, [2:5], [10+/-2]}").Root.Kind, SyntaxKind.InsideExpression);
    AssertEq(SyntaxTree.ParseExpression("{<< 8 {a, b with [0+:4]}}").Root.Kind, SyntaxKind.StreamingConcatenationExpression);
    AssertEq(SyntaxTree.ParseExpression("'{a: 1, b: 2, default: 0}").Root.Kind, SyntaxKind.AssignmentPatternExpression);
    AssertEq(SyntaxTree.ParseExpression("int'(foo) + signed'(bar) + 8'(baz)").Root.Kind, SyntaxKind.AddExpression);
});

RunTest("parser_statements_all_constructs", () =>
{
    ParseOk("""
        module stmts;
          logic clk, rst, en;
          logic [7:0] a, b, c;
          int arr[4];
          event ev;

          always_ff @(posedge clk or negedge rst) begin : proc_blk
            if (!rst) begin
              a <= 8'h00;
            end else if (en) begin
              a <= #1 b + 8'd1;
            end else begin
              unique case (b)
                8'h00, 8'h01: c = a;
                default: c = ~a;
              endcase
            end
          end : proc_blk

          initial begin
            for (int i = 0; i < 4; i++) begin
              arr[i] = i * 2;
            end
            foreach (arr[idx]) begin
              arr[idx] += 1;
            end
            do begin
              a = a - 1;
            end while (a > 0);
            repeat (3) @(posedge clk);
            fork : f1
              #5 -> ev;
              wait (en) disable fork;
            join_none
            void'(foo(1, .bar(2)));
            assert (a == 0) else $error("fail");
          end
        endmodule

        """);
});

RunTest("parser_classes_packages_constraints_dpi", () =>
{
    var tree = ParseOk("""
        package my_pkg;
          typedef enum logic [1:0] { IDLE = 2'd0, RUN = 2'd1, DONE = 2'd2 } state_e;
          typedef struct packed {
            logic valid;
            logic [7:0] data;
          } pkt_t;

          import "DPI-C" pure function int c_add(input int a, input int b);

          class base_tx #(parameter int W = 8);
            rand bit [W-1:0] payload;
            protected int id;

            constraint c_range {
              soft payload inside {[1:100]};
              solve id before payload;
            }

            function new(int id = 0);
              this.id = id;
            endfunction

            virtual function int get_id();
              return id;
            endfunction

            extern virtual task run();
          endclass : base_tx

          class ext_tx extends base_tx #(16);
            function new(int id = 1);
              super.new(id);
            endfunction
          endclass
        endpackage : my_pkg

        """);
    AssertTrue(tree.Metadata.PackageNames.SequenceEqual(["my_pkg"]));
    AssertTrue(tree.Metadata.ClassNames.SequenceEqual(["base_tx", "ext_tx"]));
});

RunTest("parser_interfaces_modports_clocking_generates", () =>
{
    ParseOk("""
        interface bus_if #(parameter int DW = 32) (input logic clk);
          logic valid;
          logic ready;
          logic [DW-1:0] data;

          modport master (output valid, output data, input ready);
          modport slave  (input valid, input data, output ready);

          clocking cb @(posedge clk);
            default input #1step output #2ns;
            input valid, data;
            output ready;
          endclocking
        endinterface

        module top #(parameter int N = 4) (
          input  logic clk,
          input  logic rst_n,
          output logic [N-1:0] done
        );
          bus_if #(.DW(16)) u_bus (.clk(clk));

          genvar g;
          generate
            for (g = 0; g < N; g = g + 1) begin : gen_lane
              if (g == 0) begin : gen_first
                assign done[g] = rst_n;
              end else begin : gen_rest
                and #(1, 2) u_and (done[g], rst_n, done[g-1]);
              end
            end
          endgenerate
        endmodule

        """);
});

RunTest("parser_sva_covergroup_udp_specify_config", () =>
{
    var tree = ParseOk("""
        module sva_and_cov(input logic clk, input logic req, input logic ack, input logic [3:0] addr);
          sequence s_handshake;
            req ##[1:3] ack;
          endsequence

          property p_req_ack;
            @(posedge clk) disable iff (!req) req |-> ##1 ack;
          endproperty

          a_req_ack: assert property (p_req_ack);

          covergroup cg @(posedge clk);
            cp_addr: coverpoint addr {
              bins low = {[0:7]};
              bins high = {[8:15]};
            }
            cx: cross cp_addr, req;
          endgroup

          specify
            (req => ack) = (1, 2);
            $setup(req, posedge clk, 3);
          endspecify
        endmodule

        primitive my_and (y, a, b);
          output y;
          input a, b;
          table
            0 0 : 0;
            0 1 : 0;
            1 0 : 0;
            1 1 : 1;
          endtable
        endprimitive

        config cfg_top;
          design work.sva_and_cov;
          default liblist work;
        endconfig

        """);
    AssertTrue(tree.Metadata.HasConfigBlocks);
});

RunTest("parser_error_recovery_and_roundtrip", () =>
{
    const string broken = "module m(input logic a); assign b = ; endmodule\n";
    var tree = SyntaxTree.FromText(broken);
    AssertTrue(tree.Diagnostics.HasErrors);
    AssertEq(tree.ToSourceString(), broken);
    string json = tree.ToCstJson(CstJsonMode.Full, pretty: true);
    AssertTrue(json.Contains("\"kind\": \"ModuleDeclaration\""));
});

RunTest("malformed_function_macro_inside_actual_arg_lossless", () =>
{
    const string src = "`define FZ_BIAS(( 16'd12\n`define FZ_XOR(a, b) ((a) ^ (b))\nmodule m(input logic [15:0] x, output logic [15:0] y);\n  always_comb y = `FZ_XOR(x, `FZ_BIAS);\nendmodule\n";
    AssertEq(SyntaxTree.FromText(src).ToSourceString(), src);
    const string ok = "`define M2(z) ((z)+1)\n`define M1(a) (a)\nmodule m2; wire w = `M1(`M2(x)); endmodule\n";
    AssertEq(SyntaxTree.FromText(ok).ToSourceString(), ok);
});

// =====================================================================});

// 4. .NET 11 / C# 15 Feature Showcase & Verification Tests
// =====================================================================});

Console.WriteLine("Running .NET 11 / C# 15 feature tests...");

RunTest("csharp15_closed_hierarchies_unions_and_extension_indexers", () =>
{
    var tree = ParseOk("module top(input logic a, output logic b);\n  assign b = a;\nendmodule\n");
    var cu = (CompilationUnitSyntax)tree.Root;

    // C# 15 extension indexer on SyntaxList<T> using ^1
    var mod = (ModuleDeclarationSyntax)cu.Members[^1];

    // C# 15 exhaustive switch over closed hierarchy PortListSyntax (NO discard arm needed!)
    string portStyle = mod.Header.Ports! switch
    {
        AnsiPortListSyntax ansi => $"ansi({ansi.Ports.Nodes.Count()})",
        NonAnsiPortListSyntax nonAnsi => $"non-ansi({nonAnsi.Ports.Nodes.Count()})",
        WildcardPortListSyntax => "wildcard",
    };
    AssertEq(portStyle, "ansi(2)");

    // C# 15 generic union SyntaxElement<T> + extension indexer [^1]
    var ansiPorts = (AnsiPortListSyntax)mod.Header.Ports!;
    string lastElemKind = ansiPorts.Ports[^1] switch
    {
        MemberSyntax m => m.Kind.AsString(),
        Token t => t.Kind.AsString(),
    };
    AssertEq(lastElemKind, "ImplicitAnsiPort");

    // C# 15 extension indexer on SourceManager: sm[BufferID] -> source text, GetEntry -> union BufferEntry
    var bufId = mod.Header.ModuleKeyword.Location.Buffer;
    AssertTrue(tree.SourceManager[bufId]?.StartsWith("module top", StringComparison.Ordinal) == true);
    string entryDesc = tree.SourceManager.GetEntry(bufId) switch
    {
        FileBufferInfo fi => $"file:{fi.Name}",
        ExpansionBufferInfo ei => $"macro:{ei.MacroName}",
        InvalidBufferInfo => "invalid",
    };
    AssertEq(entryDesc, "file:<source>");

    // C# 15 union TokenValue exhaustive switch (NO discard arm needed!)
    var litTree = SyntaxTree.ParseExpression("42");
    var lit = (LiteralExpressionSyntax)litTree.Root;
    string valDesc = lit.Literal.Value switch
    {
        NoTokenValue => "none",
        TextTokenValue tv => $"text:{tv.Text}",
        IntTokenValue iv => $"int:{iv.Value}",
        RealTokenValue rv => $"real:{rv.Value}",
        BitTokenValue bv => $"bit:{bv.Bit}",
        BaseTokenValue bs => $"base:{bs.Base}",
        TimeTokenValue tv => $"time:{tv.Value}{tv.Unit}",
        SystemNameTokenValue sn => $"sys:{sn.Name}",
        DirectiveTokenValue dv => $"dir:{dv.DirectiveKind}",
    };
    AssertEq(valDesc, "int:32'sd42");
});

// =====================================================================});

// 5. Live Differential CST JSON Parity Tests vs Upstream C++ Slang (20/20)
// =====================================================================});

Console.WriteLine($"Running Differential CST JSON parity tests (upstream oracle: {(File.Exists(UpstreamSlang) ? "FOUND" : "NOT FOUND")})...");

RunTest("diff_01_simple_module_ansi_ports", () => AssertCstParity(
    "simple_module_ansi_ports",
    "module top(input logic a, output logic [7:0] b);\n  assign b = {8{a}};\nendmodule\n"));

RunTest("diff_02_parameterized_module_and_instantiation", () => AssertCstParity(
    "parameterized_module",
    """
    module adder #(parameter int W = 8) (
      input  logic [W-1:0] a,
      input  logic [W-1:0] b,
      output logic [W-1:0] sum
    );
      assign sum = a + b;
    endmodule

    module top;
      logic [15:0] x, y, z;
      adder #(.W(16)) u0 (.a(x), .b(y), .sum(z));
    endmodule

    """));

RunTest("diff_03_non_ansi_module", () => AssertCstParity(
    "non_ansi_module",
    """
    module legacy(clk, d, q);
      input clk;
      input [3:0] d;
      output reg [3:0] q;
      always @(posedge clk) q <= d;
    endmodule

    """));

RunTest("diff_04_expressions_precedence_and_casts", () => AssertCstParity(
    "expressions",
    """
    module exprs;
      logic [7:0] a, b, c;
      assign a = b + c * 8'hFF - (b << 2);
      assign b = (a == 8'd0) ? ~c : (c & 8'b1010_0101);
      assign c = int'(a) + signed'(b);
    endmodule

    """));

RunTest("diff_05_procedural_blocks_and_control_flow", () => AssertCstParity(
    "procedural_control_flow",
    """
    module fsm(input logic clk, input logic rst, input logic go, output logic [1:0] st);
      always_ff @(posedge clk or posedge rst) begin
        if (rst) begin
          st <= 2'd0;
        end else begin
          case (st)
            2'd0: if (go) st <= 2'd1;
            2'd1: st <= 2'd2;
            default: st <= 2'd0;
          endcase
        end
      end
    endmodule

    """));

RunTest("diff_06_loops_and_functions", () => AssertCstParity(
    "loops_and_functions",
    """
    module funcs;
      function automatic int popcount(input logic [7:0] v);
        int cnt;
        cnt = 0;
        for (int i = 0; i < 8; i++) begin
          if (v[i]) cnt += 1;
        end
        return cnt;
      endfunction
    endmodule

    """));

RunTest("diff_07_package_typedef_struct_enum", () => AssertCstParity(
    "package_types",
    """
    package types_pkg;
      typedef enum logic [1:0] {
        S_IDLE = 2'd0,
        S_BUSY = 2'd1
      } state_t;

      typedef struct packed {
        logic valid;
        logic [7:0] data;
      } frame_t;
    endpackage : types_pkg

    """));

RunTest("diff_08_class_inheritance_and_constraints", () => AssertCstParity(
    "class_and_constraints",
    """
    class packet;
      rand bit [7:0] addr;
      rand bit [7:0] data;
      constraint c_addr {
        addr inside {[8'h10:8'hFF]};
      }
      function new();
        addr = 0;
      endfunction
    endclass

    """));

RunTest("diff_09_generate_for_and_if", () => AssertCstParity(
    "generate_for_if",
    """
    module gen_ex #(parameter int N = 4) (input logic [N-1:0] a, output logic [N-1:0] y);
      genvar i;
      generate
        for (i = 0; i < N; i = i + 1) begin : g_bit
          if (i == 0) begin : g_zero
            assign y[i] = ~a[i];
          end else begin : g_other
            assign y[i] = a[i];
          end
        end
      endgenerate
    endmodule

    """));

RunTest("diff_10_interface_and_modport", () => AssertCstParity(
    "interface_modport",
    """
    interface simple_if(input logic clk);
      logic req;
      logic gnt;
      modport master (output req, input gnt);
      modport slave  (input req, output gnt);
    endinterface

    """));

RunTest("diff_11_preprocessor_define_ifdef_and_comments", () => AssertCstParity(
    "preprocessor_directives",
    """
    // Header comment
    `timescale 1ns/1ps
    `define WIDTH 8
    `ifdef WIDTH
    module pp_mod(input logic [`WIDTH-1:0] a, output logic [`WIDTH-1:0] b);
      /* assign output */
      assign b = a;
    endmodule
    `endif

    """));

RunTest("diff_12_sva_property_and_assertion", () => AssertCstParity(
    "sva_property",
    """
    module sva_ex(input logic clk, input logic a, input logic b);
      property p_ab;
        @(posedge clk) a |-> ##1 b;
      endproperty
      a_ab: assert property (p_ab);
    endmodule

    """));

RunTest("diff_13_sync_fifo_rtl", () => AssertCstParity(
    "sync_fifo_rtl",
    """
    module sync_fifo #(
      parameter int DEPTH = 16,
      parameter int WIDTH = 32
    ) (
      input  logic             clk,
      input  logic             rst_n,
      input  logic             wr_en,
      input  logic             rd_en,
      input  logic [WIDTH-1:0] din,
      output logic [WIDTH-1:0] dout,
      output logic             full,
      output logic             empty
    );
      localparam int PTR_W = $clog2(DEPTH);
      logic [WIDTH-1:0] mem [0:DEPTH-1];
      logic [PTR_W:0] wr_ptr, rd_ptr;

      assign empty = (wr_ptr == rd_ptr);
      assign full  = (wr_ptr[PTR_W] != rd_ptr[PTR_W]) &&
                     (wr_ptr[PTR_W-1:0] == rd_ptr[PTR_W-1:0]);
      assign dout  = mem[rd_ptr[PTR_W-1:0]];

      always_ff @(posedge clk or negedge rst_n) begin
        if (!rst_n) begin
          wr_ptr <= '0;
          rd_ptr <= '0;
        end else begin
          if (wr_en && !full) begin
            mem[wr_ptr[PTR_W-1:0]] <= din;
            wr_ptr <= wr_ptr + 1'b1;
          end
          if (rd_en && !empty) begin
            rd_ptr <= rd_ptr + 1'b1;
          end
        end
      end
    endmodule

    """));

RunTest("diff_14_streaming_and_assignment_patterns", () => AssertCstParity(
    "streaming_and_patterns",
    """
    module stream_pat;
      logic [31:0] x, y;
      int arr [4];
      initial begin
        y = {<< 8 {x}};
        arr = '{0, 1, 2, 3};
        arr = '{default: 0};
        arr = '{4{1}};
      end
    endmodule

    """));

RunTest("diff_15_case_inside_and_foreach_and_fork", () => AssertCstParity(
    "case_inside_foreach_fork",
    """
    module ctrl;
      int arr [4];
      int x;
      initial begin
        foreach (arr[i]) begin
          case (arr[i]) inside
            [0:3]: x = 1;
            4, 5:  x = 2;
            default: x = 0;
          endcase
        end
        do begin
          x = x - 1;
        end while (x > 0);
        fork
          #5 x = 1;
          #10 x = 2;
        join_any
      end
    endmodule

    """));

RunTest("diff_16_attributes_and_gate_primitives", () => AssertCstParity(
    "attributes_and_gates",
    """
    (* keep = "true" *) module gate_ex(input wire a, input wire b, output wire y);
      (* dont_touch *) wire w;
      and #(1, 2) u1 (w, a, b);
      not u2 (y, w);
    endmodule

    """));

RunTest("diff_17_dpi_and_let_and_alias", () => AssertCstParity(
    "dpi_let_alias",
    """
    module misc;
      wire a, b;
      alias a = b;
      let max(x, y) = (x > y) ? x : y;
      import "DPI-C" pure function int c_mul(input int a, input int b);
      export "DPI-C" function sv_cb;
      function int sv_cb(int v);
        return v + 1;
      endfunction
    endmodule

    """));

RunTest("diff_18_covergroup_and_clocking", () => AssertCstParity(
    "covergroup_clocking",
    """
    module cov_clk(input logic clk, input logic [3:0] a, input logic b);
      clocking cb @(posedge clk);
        default input #1ns output #2ns;
        input a;
        output b;
      endclocking

      covergroup cg @(posedge clk);
        cp_a: coverpoint a {
          bins lo = {[0:7]};
          bins hi = {[8:15]};
        }
        cx: cross cp_a, b;
      endgroup
    endmodule

    """));

RunTest("diff_19_udp_and_config_and_specify", () => AssertCstParity(
    "udp_config_specify",
    """
    module spec_m(input logic a, output logic y);
      specify
        (a => y) = (1, 2);
      endspecify
    endmodule

    primitive udp_inv(y, a);
      output y;
      input a;
      table
        0 : 1;
        1 : 0;
      endtable
    endprimitive

    config cfg_m;
      design work.spec_m;
      default liblist work;
    endconfig

    """));

RunTest("diff_20_function_like_macros", () => AssertCstParity(
    "function_like_macros",
    """
    `define ADD(a, b) ((a) + (b))
    module mac_ex;
      int x = `ADD(1, 2);
    endmodule

    """));

Console.WriteLine("\nRunning UHDM tests...");

RunTest("uhdm_capnp_packed_roundtrip", () =>
{
    byte[] raw = new byte[64];
    raw[16] = 0x11; raw[19] = 0x42; raw[23] = 0x7f;
    for (int i = 24; i < 40; i++) raw[i] = (byte)(i + 1);
    byte[] packed = CapnpPackedStream.Pack(raw);
    byte[] unpacked = CapnpPackedStream.Unpack(packed);
    AssertEq(unpacked.Length, raw.Length);
    AssertTrue(raw.AsSpan().SequenceEqual(unpacked), "packed/unpacked mismatch");
});

RunTest("uhdm_counter_elaboration_and_roundtrip", () =>
{
    var tree = ParseOk("""
        module counter #(parameter int WIDTH = 8) (
            input  logic clk,
            input  logic rst_n,
            output logic [WIDTH-1:0] count
        );
            always_ff @(posedge clk or negedge rst_n) begin
                if (!rst_n) count <= '0;
                else count <= count + 1'b1;
            end
        endmodule
        """);
    var db = UhdmElaborator.Elaborate([tree]).Database;
    byte[] bytes = db.ToPackedBytes();
    AssertTrue(bytes.Length > 64, "expected non-empty .uhdm payload");

    var reloaded = UhdmDatabase.Load(bytes);
    AssertEq(reloaded.Designs.Count, 1);
    var design = reloaded.Designs[0];
    AssertEq(design.Name, "design");
    AssertTrue(design.GetBool(UhdmVpi.VpiElaborated), "expected elaborated=true");
    var tops = design.Many(UhdmVpi.UhdmtopModules);
    AssertEq(tops.Count, 1);
    var mod = tops[0];
    AssertEq(mod.Name, "counter");
    AssertEq(mod.DefName, "work@counter");
    AssertEq(mod.Many(UhdmVpi.VpiPort).Count, 3);
    AssertEq(mod.Many(UhdmVpi.VpiProcess).Count, 1);
    AssertEq(mod.Many(UhdmVpi.VpiProcess)[0].GetInt(UhdmVpi.VpiAlwaysType), (long)UhdmVpi.VpiAlwaysFF);
});

RunTest("uhdm_hierarchy_and_param_overrides", () =>
{
    var tree = ParseOk("""
        module adder #(parameter int W = 8) (
            input  logic [W-1:0] a,
            input  logic [W-1:0] b,
            output logic [W-1:0] sum
        );
            assign sum = a + b;
        endmodule

        module hier_top (
            input  logic [15:0] x,
            input  logic [15:0] y,
            output logic [15:0] z
        );
            adder #(.W(16)) u0 (.a(x), .b(y), .sum(z));
        endmodule
        """);
    var db = UhdmElaborator.Elaborate([tree]).Database;
    var reloaded = UhdmDatabase.Load(db.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    AssertEq(top.Name, "hier_top");
    var subs = top.Many(UhdmVpi.VpiModule);
    AssertEq(subs.Count, 1);
    AssertEq(subs[0].Name, "u0");
    AssertEq(subs[0].DefName, "work@adder");
    var pas = subs[0].Many(UhdmVpi.VpiParamAssign);
    AssertEq(pas.Count, 1);
    AssertEq(pas[0].GetFieldRef("Rhs")?.GetFieldString("VpiValue"), "INT:16");
    foreach (var p in subs[0].Many(UhdmVpi.VpiPort))
        AssertTrue(p.GetFieldRef("High_conn") is not null, "expected High_conn on child port");
});

RunTest("uhdm_function_ports_inherit_type_and_direction", () =>
{
    var tree = ParseOk("""
        module fp_top(input logic [3:0] i, output logic [7:0] o);
            function integer paeth(input integer a, b, c);
                paeth = a + b - c;
            endfunction
            function [13:0] hsh(input [7:0] a, b, c);
                hsh = {6'b0, a} ^ {6'b0, b} ^ {6'b0, c};
            endfunction
            assign o = paeth(i, 1, 2) + hsh(i, 3, 4);
        endmodule
        """);
    var db = UhdmElaborator.Elaborate([tree]).Database;
    var reloaded = UhdmDatabase.Load(db.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    int portsChecked = 0;
    foreach (var f in top.GetFieldList("Task_funcs"))
    {
        long want = f.Name == "paeth" ? 32 : 8;
        var ios = f.GetFieldList("Io_decls");
        AssertEq(ios.Count, 3);
        foreach (var io in ios)
        {
            AssertEq(io.GetFieldInt("VpiSize"), want);
            AssertEq(io.GetFieldInt("VpiDirection"), (long)UhdmVpi.VpiInput);
            portsChecked++;
        }
    }
    AssertEq(portsChecked, 6);
});

RunTest("uhdm_generate_for_and_if", () =>
{
    var tree = ParseOk("""
        module gen_top (
            input  logic [3:0] a,
            output logic [3:0] y
        );
            genvar i;
            generate
                for (i = 0; i < 4; i = i + 1) begin : g
                    if (i == 0) begin : b0
                        assign y[i] = ~a[i];
                    end else begin : b1
                        assign y[i] = a[i];
                    end
                end
            endgenerate
        endmodule
        """);
    var db = UhdmElaborator.Elaborate([tree]).Database;
    var reloaded = UhdmDatabase.Load(db.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    var arrays = top.GetFieldList("Gen_scope_arrays");
    AssertEq(arrays.Count, 1);
    var scopes = arrays[0].GetFieldList("Gen_scopes");
    AssertEq(scopes.Count, 4);
    AssertTrue(scopes[0].GetFieldList("Param_assigns")[0].LineNo > 0, "genvar param needs LineNo");
});

RunTest("uhdm_packed_struct_and_enum", () =>
{
    var tree = ParseOk("""
        typedef struct packed {
            logic       valid;
            logic [7:0] data;
        } pkt_t;

        module struct_top (
            input  pkt_t       p,
            output logic       v,
            output logic [7:0] d
        );
            always_comb begin
                v = p.valid;
                d = p.data;
            end
        endmodule
        """);
    var db = UhdmElaborator.Elaborate([tree]).Database;
    var reloaded = UhdmDatabase.Load(db.ToPackedBytes());
    AssertEq(reloaded.GetFactory(UhdmObjectType.StructTypespec).Count, 1);
    AssertEq(reloaded.GetFactory(UhdmObjectType.TypespecMember).Count, 2);
    AssertEq(reloaded.GetFactory(UhdmObjectType.HierPath).Count, 2);
});

RunTest("uhdm_unpacked_memory_and_clog2", () =>
{
    var tree = ParseOk("""
        module sync_fifo #(parameter int WIDTH = 32, parameter int DEPTH = 16) (
            input  logic clk,
            input  logic wr_en,
            input  logic [WIDTH-1:0] wr_data,
            output logic [WIDTH-1:0] rd_data
        );
            localparam int PTR_W = $clog2(DEPTH);
            logic [WIDTH-1:0] mem [0:DEPTH-1];
            logic [PTR_W-1:0] ptr;
            always_ff @(posedge clk) begin
                if (wr_en) mem[ptr] <= wr_data;
            end
            assign rd_data = mem[ptr];
        endmodule
        """);
    var db = UhdmElaborator.Elaborate([tree]).Database;
    var reloaded = UhdmDatabase.Load(db.ToPackedBytes());
    AssertEq(reloaded.GetFactory(UhdmObjectType.ArrayVar).Count, 1);
    AssertEq(reloaded.GetFactory(UhdmObjectType.ArrayVar)[0].GetFieldList("Ranges").Count, 1);
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    bool foundPtrW = false;
    foreach (var pa in top.Many(UhdmVpi.VpiParamAssign))
    {
        if (pa.GetFieldRef("Lhs")?.Name == "PTR_W")
        {
            AssertEq(pa.GetFieldRef("Rhs")?.GetFieldString("VpiValue"), "INT:4");
            foundPtrW = true;
        }
    }
    AssertTrue(foundPtrW, "expected PTR_W = $clog2(16) = 4");
});

RunTest("uhdm_bind_fpv_wrapper_auto_elaboration", () =>
{
    var tree = ParseOk("""
        module dut_checker (
            input logic clk,
            input logic [7:0] x
        );
        endmodule

        module dut (
            input logic clk,
            input logic [7:0] x,
            output logic [7:0] y
        );
            assign y = x;
        endmodule

        module dut_bind_fpv;
            bind dut dut_checker u_chk (.clk(clk), .x(x));
        endmodule
        """);
    var db = UhdmElaborator.Elaborate([tree], new ElaborationOptions { TopModule = "dut" }).Database;
    var reloaded = UhdmDatabase.Load(db.ToPackedBytes());
    var design = reloaded.Designs[0];
    var tops = design.Many(UhdmVpi.UhdmtopModules);
    AssertEq(tops.Count, 1);
    AssertEq(tops[0].Name, "dut");
    AssertEq(design.Many(UhdmVpi.UhdmallModules).Count, 2);
    var boundSubs = tops[0].Many(UhdmVpi.VpiModule);
    AssertEq(boundSubs.Count, 1);
    AssertEq(boundSubs[0].Name, "u_chk");
    AssertEq(boundSubs[0].DefName, "work@dut_checker");
    foreach (var p in boundSubs[0].Many(UhdmVpi.VpiPort))
        AssertTrue(p.GetFieldRef("High_conn") is not null, "bound checker port must have High_conn");
});

RunTest("uhdm_multidim_unpacked_array_flattening", () =>
{
    var tree = ParseOk("""
        module rf_2d (
            input  logic       clk,
            input  logic [1:0] bank,
            input  logic [2:0] idx,
            input  logic [31:0] wdata,
            output logic [31:0] rdata_dyn,
            output logic [31:0] rdata_const
        );
            logic [31:0] rf [0:3][0:7];
            always_ff @(posedge clk) begin
                rf[bank][idx] <= wdata;
            end
            assign rdata_dyn = rf[bank][idx];
            assign rdata_const = rf[2][5];
        endmodule
        """);
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var arrs = reloaded.GetFactory(UhdmObjectType.ArrayVar);
    AssertEq(arrs.Count, 1);
    var ranges = arrs[0].GetFieldList("Ranges");
    AssertEq(ranges.Count, 1);
    AssertEq(ranges[0].GetFieldRef("Left_expr")?.GetFieldString("VpiValue"), "UINT:0");
    AssertEq(ranges[0].GetFieldRef("Right_expr")?.GetFieldString("VpiValue"), "UINT:31");
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    var cas = top.Many(UhdmVpi.VpiContAssign);
    AssertEq(cas.Count, 2);
    var constBs = cas[1].GetFieldRef("Rhs");
    AssertEq(constBs?.ObjectType, UhdmObjectType.BitSelect);
    AssertEq(constBs?.GetFieldRef("VpiIndex")?.GetFieldString("VpiValue"), "UINT:21");
});

RunTest("uhdm_power_and_zero_count_concat", () =>
{
    var tree = ParseOk("""
        module lzc_serv #(parameter int LEVELS = 4, parameter int W = 8) (
            input  logic [3:0] a,
            input  logic [3:0] b,
            output logic [7:0] y,
            output logic [15:0] rep_y,
            output logic [7:0] pow_out
        );
            localparam int N = 2 ** LEVELS;
            assign y = {a, {(W - W){1'b0}}, b};
            assign rep_y = {2{a, b}};
            assign pow_out = 2 ** 3;
        endmodule
        """);
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    bool foundN = false;
    foreach (var pa in top.Many(UhdmVpi.VpiParamAssign))
    {
        if (pa.GetFieldRef("Lhs")?.Name == "N")
        {
            AssertEq(pa.GetFieldRef("Rhs")?.GetFieldString("VpiValue"), "INT:16");
            foundN = true;
        }
    }
    AssertTrue(foundN, "expected N = 2**4 = 16");
    var cas = top.Many(UhdmVpi.VpiContAssign);
    AssertEq(cas.Count, 3);
    var concatRhs = cas[0].GetFieldRef("Rhs");
    AssertEq(concatRhs?.GetInt(UhdmVpi.VpiOpType), (long)UhdmVpi.VpiConcatOp);
    AssertEq(concatRhs?.Many(UhdmVpi.VpiOperand).Count, 2);
    var repRhs = cas[1].GetFieldRef("Rhs");
    AssertEq(repRhs?.GetInt(UhdmVpi.VpiOpType), (long)UhdmVpi.VpiMultiConcatOp);
    AssertEq(repRhs?.Many(UhdmVpi.VpiOperand).Count, 2);
    var powRhs = cas[2].GetFieldRef("Rhs");
    AssertEq(powRhs?.ObjectType, UhdmObjectType.Constant);
    AssertEq(powRhs?.GetFieldString("VpiValue"), "UINT:8");
});

RunTest("uhdm_full_case_parallel_case_and_latch", () =>
{
    var tree = ParseOk("""
        module picorv_case (
            input  logic [1:0] sel,
            input  logic       en,
            input  logic [7:0] d,
            output logic [7:0] q,
            output logic [7:0] y
        );
            always_comb begin
                (* full_case, parallel_case *)
                case (sel)
                    2'b00: y = 8'h11;
                    2'b01: y = 8'h22;
                    2'b10: y = 8'h33;
                    2'b11: y = 8'h44;
                endcase
            end
            always_latch begin
                if (en) q = d;
            end
        endmodule
        """);
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var cases = reloaded.GetFactory(UhdmObjectType.CaseStmt);
    AssertEq(cases.Count, 1);
    // Attributes don't change simulation (5.12), so they must not turn into unique/priority checks.
    AssertTrue(cases[0].GetInt(UhdmVpi.VpiQualifier) is not ((long)UhdmVpi.VpiUniqueQualifier or (long)UhdmVpi.VpiPriorityQualifier),
        "an attribute adds no qualifier");
    var attrs = cases[0].Many(UhdmVpi.VpiAttribute);
    AssertEq(attrs.Count, 2);
    AssertEq(attrs[0].Name, "full_case");
    AssertEq(attrs[1].Name, "parallel_case");
    var procs = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0].Many(UhdmVpi.VpiProcess);
    AssertEq(procs.Count, 2);
    AssertEq(procs[1].GetInt(UhdmVpi.VpiAlwaysType), (long)UhdmVpi.VpiAlwaysLatch);
});

RunTest("uhdm_single_unit_cross_file_macros", () =>
{
    var sm = new SourceManager();
    var b0 = sm.AssignTextWithName("macros.svh", "`define MY_W 12\n");
    var b1 = sm.AssignTextWithName("su_top.sv",
        "module su_top(input logic [`MY_W-1:0] a, output logic [`MY_W-1:0] b);\n" +
        "  assign b = a;\n" +
        "endmodule\n");
    var tree = SyntaxTree.FromBuffers([b0, b1], sm);
    AssertTrue(!tree.Diagnostics.HasErrors, tree.FormatDiagnostics());
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    bool foundA = false;
    foreach (var v in top.Many(UhdmVpi.VpiVariables))
    {
        if (v.Name == "a")
        {
            AssertEq(v.GetInt(UhdmVpi.VpiSize), 12L);
            foundA = true;
        }
    }
    AssertTrue(foundA, "expected 12-bit signal 'a' from cross-file macro");
});

RunTest("uhdm_yosys_global_clock_and_decl_attrs", () =>
{
    var tree = ParseOk("""
        module gclk_mod (
            (* gclk *) input logic ext_clk,
            input logic d,
            output logic q1,
            output logic q2
        );
            (* anyconst *) logic [7:0] c_val;
            (* anyseq *) wire s_val;
            always @($global_clock) q1 <= d;
            always @($global_clock) q2 <= q1;
        endmodule
        """);
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    int gclkCount = 0;
    bool sawCAttr = false, sawExtAttr = false, sawSAttr = false;
    foreach (var v in top.Many(UhdmVpi.VpiVariables))
    {
        if (v.Name == "__vf_gbl_clk")
        {
            gclkCount++;
            var attrs = v.Many(UhdmVpi.VpiAttribute);
            AssertEq(attrs.Count, 1);
            AssertEq(attrs[0].Name, "gclk");
        }
        else if (v.Name == "c_val")
        {
            foreach (var a in v.Many(UhdmVpi.VpiAttribute))
                if (a.Name == "anyconst") sawCAttr = true;
        }
        else if (v.Name == "ext_clk")
        {
            foreach (var a in v.Many(UhdmVpi.VpiAttribute))
                if (a.Name == "gclk") sawExtAttr = true;
        }
    }
    foreach (var n in top.Many(UhdmVpi.VpiNet))
    {
        if (n.Name == "s_val")
        {
            foreach (var a in n.Many(UhdmVpi.VpiAttribute))
                if (a.Name == "anyseq") sawSAttr = true;
        }
    }
    AssertEq(gclkCount, 1);
    AssertTrue(sawCAttr, "expected anyconst attribute on c_val");
    AssertTrue(sawExtAttr, "expected gclk attribute on ext_clk");
    AssertTrue(sawSAttr, "expected anyseq attribute on s_val");
    var procs = top.Many(UhdmVpi.VpiProcess);
    AssertEq(procs.Count, 2);
    foreach (var p in procs)
    {
        var ec = p.GetFieldRef("Stmt");
        AssertEq(ec?.ObjectType, UhdmObjectType.EventControl);
        var cond = ec?.GetFieldRef("VpiCondition");
        AssertEq(cond?.GetInt(UhdmVpi.VpiOpType), (long)UhdmVpi.VpiPosedgeOp);
        AssertEq(cond?.Many(UhdmVpi.VpiOperand)[0].Name, "__vf_gbl_clk");
    }
});

RunTest("procedural_conditions_are_preserved", () =>
{
    // Parameter evaluation must not erase width-sensitive runtime checks.
    var tree = ParseOk("""
        module t #(parameter IMAGE=""); initial begin
            if (IMAGE != "") $stop;
            if ("other" == IMAGE) $stop;
            if ((5'b10110 << 2) != 5'b11000) $stop;
            if ((3'sb111 >>> 3) != -1) $stop;
            if ((4'b0010 <-> 4'b1000) != 1) $stop;
        end endmodule
        """);
    var db = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree], new ElaborationOptions()).Database.ToPackedBytes());
    AssertEq(db.GetFactory(UhdmObjectType.IfStmt).Count, 3);
});

RunTest("uhdm_const_if_shortcircuit_pow2_shift_and_param_override", () =>
{
    var tree = ParseOk("""
        module ptest #(parameter int W = 8, parameter int EN = 1) (
            input  logic [2:0] sh,
            output logic [W-1:0] y,
            output logic [W-1:0] p
        );
            always_comb begin
                if (EN)
                    y = '1;
                else
                    y = '0;
            end
            assign p = 2 ** sh;
        endmodule
        """);
    var opts = new ElaborationOptions
    {
        TopModule = "ptest",
        ParamOverrides = new Dictionary<string, long> { ["W"] = 16, ["EN"] = 0 },
    };
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree], opts).Database.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    bool foundY = false;
    foreach (var v in top.Many(UhdmVpi.VpiVariables))
    {
        if (v.Name == "y")
        {
            AssertEq(v.GetInt(UhdmVpi.VpiSize), 16L);
            foundY = true;
        }
    }
    AssertTrue(foundY, "expected 16-bit overridden port y");
    AssertEq(reloaded.GetFactory(UhdmObjectType.IfElse).Count, 0);
    AssertEq(reloaded.GetFactory(UhdmObjectType.IfStmt).Count, 0);
    var cas = top.Many(UhdmVpi.VpiContAssign);
    AssertEq(cas.Count, 1);
    var rhs = cas[0].GetFieldRef("Rhs");
    AssertEq(rhs?.GetInt(UhdmVpi.VpiOpType), (long)UhdmVpi.VpiLShiftOp);
    var ops = rhs!.Many(UhdmVpi.VpiOperand);
    AssertEq(ops.Count, 2);
    AssertEq(ops[0].GetFieldString("VpiValue"), "UINT:1");
    AssertEq(ops[1].Name, "sh");
});

RunTest("uhdm_type_params_and_multidim_packed", () =>
{
    var tree = ParseOk("""
        typedef struct packed {
            logic [7:0] a;
            logic [7:0] b;
        } pair_t;

        module sub #(parameter type T = logic [7:0]) (
            input  T x,
            output logic [$bits(T)-1:0] y
        );
            assign y = x;
        endmodule

        module top (
            input  logic [3:0][7:0] p,
            input  pair_t in_pair,
            output logic [7:0] byte2,
            output logic [15:0] out_pair
        );
            assign byte2 = p[2];
            sub #(.T(pair_t)) u0 (.x(in_pair), .y(out_pair));
        endmodule
        """);
    var opts = new ElaborationOptions { TopModule = "top" };
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree], opts).Database.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    bool foundP = false;
    foreach (var v in top.Many(UhdmVpi.VpiVariables))
    {
        if (v.Name == "p")
        {
            AssertEq(v.GetInt(UhdmVpi.VpiSize), 32L);
            foundP = true;
        }
    }
    AssertTrue(foundP, "expected 32-bit flattened multi-dim packed p");
    var cas = top.Many(UhdmVpi.VpiContAssign);
    AssertEq(cas.Count, 1);
    var rhs = cas[0].GetFieldRef("Rhs");
    AssertEq(rhs?.ObjectType, UhdmObjectType.PartSelect);
    AssertEq(rhs?.GetFieldRef("Left_range")?.GetFieldString("VpiValue"), "UINT:23");
    AssertEq(rhs?.GetFieldRef("Right_range")?.GetFieldString("VpiValue"), "UINT:16");
    AssertTrue(reloaded.GetFactory(UhdmObjectType.TypeParameter).Count >= 1, "expected TypeParameter node");
    var mods = top.Many(UhdmVpi.VpiModule);
    AssertEq(mods.Count, 1);
    bool foundSubY = false;
    foreach (var v in mods[0].Many(UhdmVpi.VpiVariables))
    {
        if (v.Name == "y")
        {
            AssertEq(v.GetInt(UhdmVpi.VpiSize), 16L);
            foundSubY = true;
        }
    }
    AssertTrue(foundSubY, "expected 16-bit $bits(T) output y in child instance");
});

RunTest("uhdm_sys_query_funcs_const_func_and_enum_ranges", () =>
{
    var tree = ParseOk("""
        package audit_pkg;
            localparam int PW = 6;
            typedef enum logic [2:0] { IDLE = 0, RUN[3] = 2 } state_t;
            function automatic int add1(input int v);
                return v + 1;
            endfunction
        endpackage

        module top (
            input  logic [7:0] bus,
            output logic [7:0] out_v
        );
            import audit_pkg::PW;
            import audit_pkg::RUN2;
            function automatic int double_it(input int v);
                return v * 2;
            endfunction
            localparam int L = $left(bus);
            localparam int R = $right(bus);
            localparam int S = $size(bus);
            localparam int B = $bits(bus);
            localparam int C = $countones(8'b10110010);
            localparam int O = $onehot(4'b0100);
            localparam int E = RUN2;
            localparam int F1 = double_it(PW);
            localparam int F2 = audit_pkg::add1(PW);
            assign out_v = bus;
        endmodule
        """);
    var opts = new ElaborationOptions { TopModule = "top" };
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree], opts).Database.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    var pvals = new Dictionary<string, string>();
    foreach (var p in top.Many(UhdmVpi.VpiParamAssign))
    {
        var lhs = p.GetFieldRef("Lhs");
        var rhs = p.GetFieldRef("Rhs");
        if (lhs is not null && rhs is not null)
            pvals[lhs.Name] = rhs.GetFieldString("VpiValue");
    }
    AssertEq(pvals["L"], "INT:7");
    AssertEq(pvals["R"], "INT:0");
    AssertEq(pvals["S"], "INT:8");
    AssertEq(pvals["B"], "INT:8");
    AssertEq(pvals["C"], "INT:4");
    AssertEq(pvals["O"], "INT:1");
    AssertEq(pvals["E"], "INT:4");
    AssertEq(pvals["F1"], "INT:12");
    AssertEq(pvals["F2"], "INT:7");
});

RunTest("uhdm_inside_assign_pattern_streaming_and_port_defaults", () =>
{
    var tree = ParseOk("""
        typedef struct packed {
            logic [7:0] hi;
            logic [7:0] lo;
        } s_t;

        module sub_def (
            input  logic [7:0] a = 8'hAA,
            output logic [7:0] y
        );
            assign y = a;
        endmodule

        module top (
            input  logic [3:0]  a,
            input  logic [7:0]  b,
            input  logic [31:0] x,
            output logic        in_hit,
            output logic [3:0]  ci_out,
            output s_t          st_out,
            output logic [31:0] rev_out,
            output logic [7:0]  def_out
        );
            assign in_hit = a inside {4'd0, [4'd4:4'd7], 4'd9};
            always_comb begin
                case (a) inside
                    [4'd2:4'd4]: ci_out = 4'd1;
                    default:     ci_out = 4'd0;
                endcase
            end
            assign st_out = s_t'{lo: 8'h5A, hi: b};
            assign rev_out = {<< 8 {x}};
            sub_def u_def (.y(def_out));
        endmodule
        """);
    var opts = new ElaborationOptions { TopModule = "top" };
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree], opts).Database.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    var cas = top.Many(UhdmVpi.VpiContAssign);
    AssertEq(cas.Count, 3);
    AssertEq(cas[0].GetFieldRef("Rhs")?.GetInt(UhdmVpi.VpiOpType), (long)UhdmVpi.VpiLogOrOp);
    var stRhs = cas[1].GetFieldRef("Rhs")!;
    AssertEq(stRhs.GetInt(UhdmVpi.VpiOpType), (long)UhdmVpi.VpiConcatOp);
    var stOps = stRhs.Many(UhdmVpi.VpiOperand);
    AssertEq(stOps.Count, 2);
    AssertEq(stOps[0].Name, "b");
    AssertEq(stOps[1].GetFieldString("VpiValue"), "HEX:5a");
    var revRhs = cas[2].GetFieldRef("Rhs")!;
    // The reversal stays one stream operator so that a wider target can still be
    // left-aligned (IEEE 1800-2023 11.4.14). VpiSize carries the slice size.
    AssertEq(revRhs.GetInt(UhdmVpi.VpiOpType), (long)UhdmVpi.VpiStreamRLOp);
    AssertEq(revRhs.GetFieldInt("VpiSize"), 8L);
    var revOps = revRhs.Many(UhdmVpi.VpiOperand);
    AssertEq(revOps.Count, 1);
    AssertEq(revOps[0].Name, "x");
    var citems = reloaded.GetFactory(UhdmObjectType.CaseItem);
    AssertTrue(citems.Count >= 1, "expected CaseItem");
    var bounds = citems[0].Many(UhdmVpi.VpiExpr);
    AssertEq(bounds.Count, 1);
    AssertEq(bounds[0].GetFieldRef("Left_expr")?.GetFieldString("VpiValue"), "DEC:2");
    AssertEq(bounds[0].GetFieldRef("Right_expr")?.GetFieldString("VpiValue"), "DEC:4");
    var subMods = top.Many(UhdmVpi.VpiModule);
    AssertEq(subMods.Count, 1);
    bool boundDefault = false;
    foreach (var p in subMods[0].Many(UhdmVpi.VpiPort))
    {
        if (p.Name == "a")
        {
            var hc = p.GetFieldRef("High_conn");
            AssertTrue(hc is not null, "expected High_conn default for unconnected port a");
            AssertEq(hc!.GetFieldString("VpiValue"), "HEX:aa");
            boundDefault = true;
        }
    }
    AssertTrue(boundDefault, "expected port a with bound default");
});

RunTest("uhdm_foreach_do_while_immediate_assert_and_sv2023_diag", () =>
{
    var tree = ParseOk("""
        module top (
            input  logic [7:0] a,
            output logic [7:0] sum
        );
            logic [7:0] arr [0:3];
            localparam int ARR_SZ = $size(arr);
            localparam int ARR_BITS = $bits(arr);
            always_comb begin
                sum = 8'd0;
                foreach (arr[i]) begin
                    arr[i] = a + i[7:0];
                    sum = sum + arr[i];
                end
                do begin
                    if (a == 8'd0) break;
                    if (a == 8'd1) continue;
                    sum = sum + 8'd1;
                end while (1'b0);
                p_nz: assert (a != 8'hFF);
                assume (a != 8'hFE);
                cover (a == 8'h00);
            end
        endmodule
        """);
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    AssertTrue(reloaded.GetFactory(UhdmObjectType.ForStmt).Count >= 1, "expected foreach->ForStmt");
    AssertTrue(reloaded.GetFactory(UhdmObjectType.DoWhile).Count >= 1, "expected DoWhile");
    AssertTrue(reloaded.GetFactory(UhdmObjectType.BreakStmt).Count >= 1, "expected BreakStmt");
    AssertTrue(reloaded.GetFactory(UhdmObjectType.ContinueStmt).Count >= 1, "expected ContinueStmt");
    AssertEq(reloaded.GetFactory(UhdmObjectType.ImmediateAssert).Count, 1);
    AssertEq(reloaded.GetFactory(UhdmObjectType.ImmediateAssume).Count, 1);
    AssertEq(reloaded.GetFactory(UhdmObjectType.ImmediateCover).Count, 1);
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    var pvals = new Dictionary<string, string>();
    foreach (var p in top.Many(UhdmVpi.VpiParamAssign))
    {
        var lhs = p.GetFieldRef("Lhs");
        var rhs = p.GetFieldRef("Rhs");
        if (lhs is not null && rhs is not null)
            pvals[lhs.Name] = rhs.GetFieldString("VpiValue");
    }
    AssertEq(pvals["ARR_SZ"], "INT:4");
    AssertEq(pvals["ARR_BITS"], "INT:32");

    var bad = SyntaxTree.FromText("module m; localparam string S = \"\"\"hi\"\"\"; endmodule");
    string diagStr = bad.FormatDiagnostics();
    AssertTrue(diagStr.Contains("version 1800-2017"), $"expected version 1800-2017 in diag, got: {diagStr}");
    AssertTrue(!diagStr.Contains("{}"), $"unexpected unformatted placeholder in diag: {diagStr}");
});

RunTest("uhdm_const_user_func_folding_and_lfsr_matrix", () =>
{
    var tree = ParseOk("""
        module mini_lfsr #(
            parameter LFSR_WIDTH = 32,
            parameter LFSR_POLY = 32'h04c11db7,
            parameter LFSR_CONFIG = "GALOIS",
            parameter DATA_WIDTH = 64,
            parameter STYLE = "AUTO"
        ) (
            input  wire [7:0] dyn_in,
            output wire [7:0] dyn_out,
            output wire [LFSR_WIDTH+DATA_WIDTH-1:0] m0,
            output wire [LFSR_WIDTH+DATA_WIDTH-1:0] m1,
            output wire [LFSR_WIDTH+DATA_WIDTH-1:0] m2,
            output wire [LFSR_WIDTH+DATA_WIDTH-1:0] m3
        );
            localparam STYLE_INT = (STYLE == "AUTO") ? "REDUCTION" : STYLE;

            function [LFSR_WIDTH+DATA_WIDTH-1:0] lfsr_mask(input [31:0] index);
                reg [LFSR_WIDTH-1:0] lfsr_mask_state [LFSR_WIDTH-1:0];
                reg [DATA_WIDTH-1:0] lfsr_mask_data [LFSR_WIDTH-1:0];
                reg [LFSR_WIDTH-1:0] state_val;
                reg [DATA_WIDTH-1:0] data_val;
                reg [DATA_WIDTH-1:0] data_mask;
                integer i, j;
                begin
                    for (i = 0; i < LFSR_WIDTH; i = i + 1) begin
                        lfsr_mask_state[i] = 0;
                        lfsr_mask_state[i][i] = 1'b1;
                        lfsr_mask_data[i] = 0;
                    end
                    for (data_mask = {1'b1, {DATA_WIDTH-1{1'b0}}}; data_mask != 0; data_mask = data_mask >> 1) begin
                        if (LFSR_CONFIG == "GALOIS") begin
                            state_val = lfsr_mask_state[LFSR_WIDTH-1];
                            data_val = lfsr_mask_data[LFSR_WIDTH-1] ^ data_mask;
                            for (j = LFSR_WIDTH-1; j > 0; j = j - 1) begin
                                if (LFSR_POLY & (1 << j)) begin
                                    lfsr_mask_state[j] = lfsr_mask_state[j-1] ^ state_val;
                                    lfsr_mask_data[j] = lfsr_mask_data[j-1] ^ data_val;
                                end else begin
                                    lfsr_mask_state[j] = lfsr_mask_state[j-1];
                                    lfsr_mask_data[j] = lfsr_mask_data[j-1];
                                end
                            end
                            lfsr_mask_state[0] = state_val;
                            lfsr_mask_data[0] = data_val;
                        end
                    end
                    lfsr_mask = {lfsr_mask_data[index], lfsr_mask_state[index]};
                end
            endfunction

            function [7:0] add1(input [7:0] x);
                add1 = x + 8'd1;
            endfunction

            assign dyn_out = add1(dyn_in);

            wire [LFSR_WIDTH+DATA_WIDTH-1:0] masks [0:3];
            genvar n;
            generate
                if (STYLE_INT == "REDUCTION") begin : gen_red
                    for (n = 0; n < 4; n = n + 1) begin : loop_n
                        wire [LFSR_WIDTH+DATA_WIDTH-1:0] mask = lfsr_mask(n);
                        assign masks[n] = mask;
                    end
                end
            endgenerate

            assign m0 = masks[0];
            assign m1 = masks[1];
            assign m2 = masks[2];
            assign m3 = masks[3];
        endmodule
        """);
    var opts = new ElaborationOptions { TopModule = "mini_lfsr" };
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree], opts).Database.ToPackedBytes());

    var calls = reloaded.GetFactory(UhdmObjectType.FuncCall);
    AssertEq(calls.Count, 1);
    AssertEq(calls[0].Name, "add1");

    var foldedHex = new List<string>();
    foreach (var ca in reloaded.GetFactory(UhdmObjectType.ContAssign))
    {
        var lhs = ca.GetFieldRef("Lhs");
        var rhs = ca.GetFieldRef("Rhs");
        if (lhs is not null && lhs.Name == "mask" && rhs is not null && rhs.ObjectType == UhdmObjectType.Constant)
        {
            AssertEq(rhs.GetInt(UhdmVpi.VpiSize), 96L);
            AssertEq(rhs.GetInt(UhdmVpi.VpiConstType), (long)UhdmVpi.VpiHexConst);
            foldedHex.Add(rhs.GetFieldString("VpiValue"));
        }
    }
    AssertEq(foldedHex.Count, 4);
    AssertEq(foldedHex[0], "HEX:b4e5b025f7011641b4e5b025");
    AssertEq(foldedHex[1], "HEX:dd2ed06e19033ac3dd2ed06e");
    AssertEq(foldedHex[2], "HEX:eb810f9c50763c70eb810f9");
    AssertEq(foldedHex[3], "HEX:1d7021f38a0ec78e1d7021f3");
});

RunTest("uhdm_nested_concat_flatten_and_static_queries", () =>
{
    var tree = ParseOk("""
        module m #(parameter int W = 8) (
            input  logic [W-1:0] a,
            input  logic [W-1:0] b,
            input  logic [W-1:0] c,
            output logic [3*W-1:0] y,
            output logic [$high(a):$low(a)] z
        );
            localparam int SZ = $size(a);
            localparam int HI = $high(a);
            assign y = {a, {b, {0{a}}, c}};
            assign z = a;
        endmodule
        """);
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    var cas = top.Many(UhdmVpi.VpiContAssign);
    AssertEq(cas.Count, 2);
    var rhsY = cas[0].GetFieldRef("Rhs");
    AssertEq(rhsY?.GetInt(UhdmVpi.VpiOpType), (long)UhdmVpi.VpiConcatOp);
    var ops = rhsY!.Many(UhdmVpi.VpiOperand);
    AssertEq(ops.Count, 3);
    AssertEq(ops[0].Name, "a");
    AssertEq(ops[1].Name, "b");
    AssertEq(ops[2].Name, "c");

    bool foundZ = false;
    foreach (var v in top.Many(UhdmVpi.VpiVariables))
    {
        if (v.Name == "z")
        {
            AssertEq(v.GetInt(UhdmVpi.VpiSize), 8L);
            foundZ = true;
        }
    }
    AssertTrue(foundZ, "expected 8-bit port z from [$high(a):$low(a)]");
});

RunTest("uhdm_audit_regressions_and_dotnet11_features", () =>
{
    var tree = ParseOk("""
        module audit_top (
            input  logic [7:0] din,
            output logic [7:0] sum_out,
            output logic [31:0] udiv_out,
            output logic [7:0] se_out
        );
            function automatic logic [7:0] sum2(input logic [7:0] a, b);
                return a + b;
            endfunction

            function automatic int unsigned udiv2(input int unsigned a, b);
                return a / b;
            endfunction

            function automatic logic [7:0] side_fx(input logic [7:0] x, output logic [7:0] y);
                y = x + 8'd1;
                return x;
            endfunction

            logic [7:0] tmp_y;
            assign sum_out  = sum2(8'h12, 8'h34);
            assign udiv_out = udiv2(32'h80000000, 32'd2);
            assign se_out   = side_fx(8'h05, tmp_y);
        endmodule
        """);
    var opts = new ElaborationOptions { TopModule = "audit_top" };
    var packed = UhdmElaborator.Elaborate([tree], opts).Database.ToPackedBytes();

    // 1. Verify RootDesignsPointerSlot (slot 0) is populated on the wire.
    var reader = CapnpMessageReader.FromPacked(packed);
    var root = reader.GetRootStruct();
    AssertTrue(!root.IsNull, "expected valid Cap'n Proto root struct");
    var designList = root.ReadList(0); // RootDesignsPointerSlot
    AssertEq(designList.Count, 1);

    var reloaded = UhdmDatabase.Load(packed);
    AssertEq(reloaded.Designs.Count, 1);
    var design = reloaded.Designs[0];

    // 2. Verify C# 15 extension members, extension indexer, ReadOnlySpan<char> lookups, and UhdmFieldValue union.
    var top = design.Many(UhdmVpi.UhdmtopModules)[0];
    AssertTrue(top.IsScope, "expected ModuleInst.IsScope == true");
    AssertTrue(UhdmObjectType.ModuleInst.IsConcrete, "expected ModuleInst.IsConcrete == true");
    AssertEq(UhdmObjectType.ModuleInst.ClassName, "module_inst");
    AssertEq(top.GetFieldString("VpiName".AsSpan()), "audit_top");
    AssertTrue(top.TryGetFieldValue("VpiName".AsSpan(), out var nameUnion), "expected TryGetFieldValue hit");
    AssertEq(nameUnion.Value as string, "audit_top");
    AssertTrue(ReferenceEquals(top[UhdmVpi.VpiParent], design), "expected C# 15 extension indexer [VpiParent] to resolve");
    AssertEq(top.GetInt(UhdmVpi.VpiType), (long)UhdmVpi.VpiModule);
    AssertTrue(top.Many(UhdmVpi.VpiVariables)[0].IsSignal, "expected LogicVar.IsSignal == true");

    // 3. side_fx has an output port -> MUST NOT fold; sum2 & udiv2 MUST fold.
    var calls = reloaded.GetFactory(UhdmObjectType.FuncCall);
    AssertEq(calls.Count, 1);
    AssertEq(calls[0].Name, "side_fx");

    var caVals = new Dictionary<string, string>();
    foreach (var ca in top.Many(UhdmVpi.VpiContAssign))
    {
        var lhs = ca.GetFieldRef("Lhs");
        var rhs = ca.GetFieldRef("Rhs");
        if (lhs is not null && rhs is not null && rhs.ObjectType == UhdmObjectType.Constant)
            caVals[lhs.Name] = rhs.GetFieldString("VpiValue");
    }
    AssertEq(caVals["sum_out"], "HEX:46");
    AssertEq(caVals["udiv_out"], "HEX:40000000");

    // 4. Verify Cap'n Proto bounds / zip-bomb rejection.
    bool threwTrunc = false;
    try { _ = CapnpPackedStream.Unpack([0xFF, 0x01, 0x02]); }
    catch (InvalidDataException) { threwTrunc = true; }
    AssertTrue(threwTrunc, "expected truncated packed stream to throw InvalidDataException");

    bool threwLimit = false;
    try { _ = CapnpPackedStream.Unpack([0x00, 0xFF], maxUnpackedBytes: 128); }
    catch (InvalidDataException) { threwLimit = true; }
    AssertTrue(threwLimit, "expected oversized zero-word run to throw InvalidDataException");
});

RunTest("uhdm_formal_silicon_parser_and_elaborator_regressions", () =>
{
    const string src = """
        module formal_regressions #(
            parameter int unsigned DataWidth = 8,
            parameter type data_t = logic [DataWidth-1:0]
        ) (
            input  wire        clk,
            input  wire        rst,
            input  wire        s0,
            input  wire        s1,
            input  wire [7:0]  a,
            input  wire [7:0]  b,
            input  wire [7:0]  c,
            input  wire        v,
            input  wire        stall,
            input  wire [3:0]  cnt,
            output wire [7:0]  y,
            output reg         zero,
            output reg  [3:0]  f_nreqs, f_nacks, f_outstanding
        );
            // 1. Nested ternary ?: must NOT be parsed as Min:Typ:Max
            assign y = s0 ? (s1 ? a : b) : c;

            // 2. Parenthesized <= inside NBA RHS must be LessThanEqual (VpiLeOp), not NBA
            always @(posedge clk) begin
                zero <= (cnt <= 4'd1);
            end

            // 3. Empty assertion action block `;` must NOT steal enclosing if-else
            always @(posedge clk)
            if (rst)
                assume(!v);
            else if (stall)
            begin
                assume(v);
                assume(a == 8'h5a);
            end

            // 4. Packed array dimensions on user-defined typedef
            data_t [1:0] mem_d, mem_q;
            always_comb mem_d = mem_q;

            // 5. Verilog-2001 non-ANSI PortDeclaration inside function body
            function [7:0] mask_fn;
                input [7:0] x;
                input [7:0] m;
                mask_fn = x & m;
            endfunction

            // 6. Multi-declarator ANSI output ports f_nreqs, f_nacks, f_outstanding
            always @(posedge clk) begin
                f_nreqs <= cnt;
                f_nacks <= cnt;
                f_outstanding <= cnt;
            end
        endmodule
        """;

    var tree = SyntaxTree.FromText(src);
    AssertEq(tree.Diagnostics.Count, 0);
    var db = UhdmElaborator.Elaborate([tree], new ElaborationOptions()).Database;
    var top = db.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];

    // 1. Nested ternary -> 2 VpiConditionOp
    int condOps = db.GetFactory(UhdmObjectType.Operation)
        .Count(n => n.GetFieldInt("VpiOpType") == UhdmVpi.VpiConditionOp);
    AssertEq(condOps, 2);

    // 2. Parenthesized <= inside NBA -> 1 VpiLeOp
    int leOps = db.GetFactory(UhdmObjectType.Operation)
        .Count(n => n.GetFieldInt("VpiOpType") == UhdmVpi.VpiLeOp);
    AssertEq(leOps, 1);

    // 3. Empty action block `;` did not steal else-if -> 3 ImmediateAssume
    int assumes = db.GetFactory(UhdmObjectType.ImmediateAssume).Count;
    AssertEq(assumes, 3);

    // 4. Packed typedef arrays mem_d and mem_q exist as 16-bit LogicVar
    bool foundMemD = false, foundMemQ = false;
    foreach (var vn in top.Many(UhdmVpi.VpiVariables))
    {
        if (vn.Name is "mem_d" or "mem_q")
        {
            AssertEq(vn.ObjectType, UhdmObjectType.LogicVar);
            AssertEq(vn.GetFieldInt("VpiSize"), 16L);
            if (vn.Name == "mem_d") foundMemD = true;
            if (vn.Name == "mem_q") foundMemQ = true;
        }
    }
    AssertTrue(foundMemD && foundMemQ, "expected packed typedef arrays mem_d and mem_q");

    // 5. Verilog-2001 non-ANSI function PortDeclaration -> 2 Io_decls
    var fn = top.Many(UhdmVpi.VpiTaskFunc)[0];
    AssertEq(fn.Many(UhdmVpi.VpiIODecl).Count, 2);

    // 6. Multi-declarator ANSI ports f_nreqs, f_nacks, f_outstanding all Output + 4-bit
    foreach (var pname in new[] { "f_nreqs", "f_nacks", "f_outstanding" })
    {
        var port = top.Many(UhdmVpi.VpiPort).FirstOrDefault(p => p.Name == pname);
        AssertTrue(port is not null, $"missing port {pname}");
        AssertEq(port!.GetFieldInt("VpiDirection"), (long)UhdmVpi.VpiOutput);
        var lc = port.GetFieldRef("Low_conn")!;
        var sig = lc.GetFieldRef("Actual_group") ?? lc;
        AssertEq(sig.GetFieldInt("VpiSize"), 4L);
    }
});

// =====================================================================});

// IEEE 1800 Compliance & Veloformal Audit Parity Tests
// =====================================================================});

Console.WriteLine("Running IEEE 1800 Compliance & Veloformal Audit tests...");

RunTest("lexer_specify_polarity_path_operators", () =>
{
    var (tokens, diags) = LexText("a +=> b; c -=> d; e += f; g -= h;");
    AssertEq(diags.Count, 0);
    TokenKind[] expected =
    [
        TokenKind.Identifier, TokenKind.Plus, TokenKind.EqualsArrow, TokenKind.Identifier, TokenKind.Semicolon,
        TokenKind.Identifier, TokenKind.Minus, TokenKind.EqualsArrow, TokenKind.Identifier, TokenKind.Semicolon,
        TokenKind.Identifier, TokenKind.PlusEqual, TokenKind.Identifier, TokenKind.Semicolon,
        TokenKind.Identifier, TokenKind.MinusEqual, TokenKind.Identifier, TokenKind.Semicolon,
        TokenKind.EndOfFile,
    ];
    AssertEq(tokens.Count, expected.Length);
    for (int i = 0; i < expected.Length; i++)
        AssertEq(tokens[i].Kind, expected[i], $"token[{i}] expected {expected[i]}, got {tokens[i].Kind}");
});

RunTest("preprocessor_ieee1800_coverage_macros_and_define_include", () =>
{
    var (toks, diags) = PreprocessTokens(
        "`SV_COV_START `SV_COV_STOP `SV_COV_RESET `SV_COV_CHECK " +
        "`SV_COV_MODULE `SV_COV_HIER `SV_COV_ASSERTION `SV_COV_FSM_STATE " +
        "`SV_COV_STATEMENT `SV_COV_TOGGLE `SV_COV_OVERFLOW `SV_COV_ERROR " +
        "`SV_COV_NOCOV `SV_COV_OK `SV_COV_PARTIAL");
    AssertEq(diags.Count, 0);
    string joined = string.Join(" ", toks);
    AssertEq(joined, "0 1 2 3 10 11 20 21 22 23 - 2 - 1 0 1 2");

    // Verify `define containing `include (both quoted and angle-bracket via system include dir)
    string tmpDir = Path.Combine(Path.GetTempPath(), $"vfe_cs_inc_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpDir);
    try
    {
        File.WriteAllText(Path.Combine(tmpDir, "inc_q.svh"), "int q_var;");
        File.WriteAllText(Path.Combine(tmpDir, "inc_a.svh"), "int a_var;");
        string mainFile = Path.Combine(tmpDir, "top.sv");
        File.WriteAllText(mainFile, """
            `define INC_Q `include "inc_q.svh"
            `define INC_A `include <inc_a.svh>
            module m;
                `INC_Q
                `INC_A
            endmodule
            """);

        var sm = new SourceManager();
        sm.AddSystemDirectory(tmpDir);
        var buf = sm.ReadSource(mainFile);
        var d2 = new DiagnosticCollection();
        var pp = new Preprocessor(sm, d2);
        pp.PushSource(buf);
        var parser = new Parser(pp);
        var unit = parser.ParseCompilationUnit();
        AssertEq(d2.Count, 0, $"unexpected diagnostics ({d2.Count})");
        AssertEq(unit.Members.Items.Length, 1);
    }
    finally
    {
        Directory.Delete(tmpDir, recursive: true);
    }
});

RunTest("parser_ieee1800_randsequence_full", () =>
{
    ParseOk("""
        module m;
            int x;
            initial begin
                randsequence(main)
                    main : first second | third;
                    first : rand join a b | rand join (0.5) a b;
                    second : if (x) a else b | repeat (3) a;
                    third : case (x)
                        0: a;
                        1, 2: b;
                        default: a;
                    endcase;
                    a : { x = 1; } := 1 | { x = 2; } := 2 { x = 3; };
                    b : { x = 4; };
                endsequence
            end
        endmodule
        """);
});

RunTest("parser_ieee1800_classes_methods_and_constraints", () =>
{
    ParseOk("""
        interface class IA;
            pure virtual function void f(logic, logic[], input, const ref int x);
        endclass
        interface class IB;
        endclass
        interface class IC extends IA, IB;
        endclass
        class static C #(parameter type T = int, U = logic, int N = 4:3:9) implements IC;
            virtual class NestedV;
            endclass
            interface class NestedI;
            endclass
            rand bit q;
            rand int x;
            constraint c { q -> { x == 1; } }
            extern function new();
            virtual function void f(logic a, logic b[], input int c, const ref int x);
            endfunction
        endclass
        function C::new();
            nettype real rnet;
            const ref int y;
        endfunction : new
        class automatic D extends uvm_tlm_if_base #(int, P::C#());
        endclass
        module iface_ext;
            task a.Read(input int x);
            endtask
        endmodule
        """);
});

RunTest("parser_ieee1800_covergroup_full", () =>
{
    ParseOk("""
        module m;
            logic [3:0] a, b;
            covergroup cg @@(begin foo or end bar);
                ;
                typedef logic [3:0] nibble_t;
                function int helper(int v); return v; endfunction
                nibble_t cp_a: coverpoint a {
                    ;
                    bins t = (0 => [1:2] [*2] => 3), (1 [->1:2] => 2 [=2]);
                    bins idw = a with (item > 0);
                }
                cp_b: coverpoint b;
                cx: cross cp_a, cp_b {
                    bins sel1 = !binsof(cp_a) intersect {[0:3]} && binsof(cp_b) with (item > 1);
                    bins sel2 = !(binsof(cp_a) || binsof(cp_b));
                    ignore_bins ign = default;
                }
            endgroup
        endmodule
        """);
});

RunTest("parser_ieee1800_sva_and_events", () =>
{
    ParseOk("""
        module m;
            logic clk, a, b, c, foo;
            always @((a) && (b)) ;
            always @$global_clock ;
            always_comb begin
                if (foo ? a : b) ;
                if (foo matches .x ? 1 : 0) ;
            end
            property p(event ev = posedge clk, untyped x = default);
                (@(posedge b) a iff b) and (not (((c))[*3])) or (a[+] ##1 b);
            endproperty
            assert property (p(@(posedge clk), , posedge a));
            assert property (p(@$global_clock, default, @(clk) a));
        endmodule
        """);
});

RunTest("parser_ieee1800_types_for_udp_checkers_specify", () =>
{
    ParseOk("""
        extern primitive ext_udp (output y, input a, b);
        primitive ansi_udp ((* attr *) output reg q = 0, (* attr2 *) input d, clk);
            table
                0 (01) : ? : 0;
                1 (01) : ? : 1;
            endtable
        endprimitive
        primitive wild_udp (.*);
            (* a1 *) output y;
            (* a2 *) input a;
            table
                0 : 1;
                1 : 0;
            endtable
        endprimitive
        package p;
            typedef logic [7:0] data_t;
            checker chk(input logic x);
            endchecker
        endpackage
        checker c1(input logic x);
        endchecker
        module m(y);
            I.mod y;
            typedef y.data_t my_data_t;
            typedef y[0].data_t elem_t;
            p::data_t [1:0] mem_d;
            int arr [3];
            assign arr = type(arr)'{1, 2, 3};
            ansi_udp (strong0, weak1) u_udp(q, d, clk);
            sub #66 u_sub(a);
            p::chk c_inst(a);
            $unit::c1 u_c1(a);
            defparam u_sub.P = 1:2:3;
            initial begin
                for (enum {A, B} f = A; f <= B; f++) ;
                p::chk proc_c(a);
                $unit::c1 proc_c2(a);
            end
            specify
                specparam PATHPULSE$ = (1:2:3, 4:5:6);
                pulsestyle_onevent q;
                pulsestyle_ondetect q;
                showcancelled q;
                noshowcancelled q;
                if (en) (a +=> b) = 1:2:3, 4:5:6;
                ifnone (a -=> b) = 2;
                (posedge clk => (q +: d)) = (1, 2);
                $setuphold(edge[01, 10] clk, d &&& en, 1:2:3, 4:5:6);
            endspecify
        endmodule
        bind m p::chk b_chk(a);
        """);
});

RunTest("uhdm_scoped_packed_dims_pkg_typedef", () =>
{
    var tree = ParseOk("""
        package pkg;
            typedef logic [7:0] data_t;
        endpackage
        module top (
            input  pkg::data_t [1:0] mem_d,
            output pkg::data_t [1:0] mem_q
        );
            assign mem_q = mem_d;
        endmodule
        """);
    var opts = new ElaborationOptions { TopModule = "top" };
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree], opts).Database.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];

    bool foundMemD = false, foundMemQ = false;
    foreach (var v in top.Many(UhdmVpi.VpiVariables))
    {
        if (v.Name == "mem_d")
        {
            AssertEq(v.GetInt(UhdmVpi.VpiSize), 16L, "expected pkg::data_t [1:0] mem_d to have width 16");
            foundMemD = true;
        }
        else if (v.Name == "mem_q")
        {
            AssertEq(v.GetInt(UhdmVpi.VpiSize), 16L, "expected pkg::data_t [1:0] mem_q to have width 16");
            foundMemQ = true;
        }
    }
    AssertTrue(foundMemD && foundMemQ, "expected both mem_d and mem_q variables in elaborated UHDM");
});

RunTest("uhdm_concurrent_sva_assertions_and_properties", () =>
{
    var tree = ParseOk("""
        module sva_top (
            input logic clk,
            input logic rst,
            input logic req,
            input logic gnt,
            input logic ack
        );
            sequence s_req_gnt;
                req ##[1:$] gnt;
            endsequence

            property p_liveness;
                @(posedge clk) disable iff (rst)
                req |-> s_eventually gnt;
            endproperty

            p_assert_live: assert property (p_liveness);
            p_assume_fair: assume property (@(posedge clk) disable iff (rst) req |=> ##2 ack);
            p_cover_seq:   cover property (@(posedge clk) disable iff (rst) s_req_gnt);
            p_repeat:      assert property (@(posedge clk) disable iff (rst) req[*2] |-> gnt);
            always_ff @(posedge clk) if (!$initstate) assert (req || !req);
        endmodule
        """);
    var opts = new ElaborationOptions { TopModule = "sva_top" };
    var reloaded = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree], opts).Database.ToPackedBytes());
    var top = reloaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];

    AssertEq(top.GetFieldList("Sequence_decls").Count, 1, "expected 1 SequenceDecl");
    AssertEq(top.GetFieldList("Property_decls").Count, 1, "expected 1 PropertyDecl");
    var assertions = top.GetFieldList("Assertions");
    AssertEq(assertions.Count, 4, "expected 4 concurrent assertions");

    AssertEq(assertions[0].ObjectType, UhdmObjectType.AssertStmt, "assert 0 type");
    AssertEq(assertions[0].GetFieldString("VpiName"), "p_assert_live", "assert 0 name");
    AssertEq(assertions[1].ObjectType, UhdmObjectType.Assume, "assert 1 type");
    AssertEq(assertions[1].GetFieldString("VpiName"), "p_assume_fair", "assert 1 name");
    AssertEq(assertions[2].ObjectType, UhdmObjectType.Cover, "assert 2 type");
    AssertEq(assertions[2].GetFieldString("VpiName"), "p_cover_seq", "assert 2 name");
    AssertEq(assertions[3].ObjectType, UhdmObjectType.AssertStmt, "assert 3 type");
    AssertEq(assertions[3].GetFieldString("VpiName"), "p_repeat", "assert 3 name");

    bool HasOp(long op) => reloaded.GetFactory(UhdmObjectType.Operation).Any(n => n.GetFieldInt("VpiOpType") == op);
    AssertTrue(HasOp(UhdmVpi.VpiOverlapImplyOp), "expected VpiOverlapImplyOp");
    AssertTrue(HasOp(UhdmVpi.VpiNonOverlapImplyOp), "expected VpiNonOverlapImplyOp");
    AssertTrue(HasOp(UhdmVpi.VpiSEventuallyOp), "expected VpiSEventuallyOp");
    AssertTrue(HasOp(UhdmVpi.VpiCycleDelayOp), "expected VpiCycleDelayOp");
    AssertTrue(HasOp(UhdmVpi.VpiConsecRepeatOp), "expected VpiConsecRepeatOp");
    AssertTrue(reloaded.GetFactory(UhdmObjectType.PropertyInst).Count > 0, "expected PropertyInst");
    AssertTrue(reloaded.GetFactory(UhdmObjectType.SequenceInst).Count > 0, "expected SequenceInst");
    AssertTrue(reloaded.GetFactory(UhdmObjectType.SysFuncCall).Any(n => n.GetFieldString("VpiName") == "$initstate"), "expected $initstate SysFuncCall");
});

// =====================================================================});

// RailwayForge Errors-as-Values Adoption Tests
// =====================================================================});

Console.WriteLine("Running RailwayForge errors-as-values tests...");

RunTest("railwayforge_source_and_syntax_tree_results", () =>
{
    var sm = new SourceManager();
    var missing = sm.TryReadSource("/nonexistent/path/definitely_missing_999.sv");
    AssertTrue(missing.IsError, "expected SourceRead failure for missing file");
    AssertTrue(missing.TryGetError(out var missingErr) && missingErr is VfeError.SourceRead { Code: "SOURCE_READ" },
        "expected VfeError.SourceRead");

    var missingHdr = sm.TryReadHeader("missing_hdr_999.svh", SourceLocation.NoLocation, false);
    AssertTrue(missingHdr.IsError, "expected IncludeNotFound failure");
    AssertTrue(missingHdr.TryGetError(out var hdrErr) && hdrErr is VfeError.IncludeNotFound { Code: "INCLUDE_NOT_FOUND" },
        "expected VfeError.IncludeNotFound");

    var okParse = SyntaxTree.ParseStrict("module ok_m(input logic a, output logic b); assign b = a; endmodule");
    AssertTrue(okParse.IsOk, "expected ParseStrict success");

    var badParse = SyntaxTree.ParseStrict("module broken(input logic a; endmodule");
    AssertTrue(badParse.IsError, "expected ParseStrict failure on syntax error");
    AssertTrue(badParse.TryGetError(out var parseErr) && parseErr is VfeError.ParseFailed { Code: "PARSE_FAILED" } pf && pf.Diagnostics.Count > 0,
        "expected VfeError.ParseFailed with diagnostics");

    var missingTree = SyntaxTree.TryFromFile("/nonexistent/path/definitely_missing_999.sv");
    AssertTrue(missingTree.TryGetError(out var treeErr) && treeErr is VfeError.SourceRead, "expected TryFromFile SourceRead");
});

RunTest("railwayforge_capnp_and_uhdm_zero_exception_paths", () =>
{
    var empty = CapnpPackedStream.TryUnpack([]);
    AssertTrue(empty.TryGetError(out var emptyErr) && emptyErr is VfeError.CapnpFormat { Code: "CAPNP_FORMAT" },
        "expected CapnpFormat on empty stream");

    var trunc = CapnpPackedStream.TryUnpack([0xFF, 0x01, 0x02]);
    AssertTrue(trunc.TryGetError(out var truncErr) && truncErr is VfeError.CapnpFormat,
        "expected CapnpFormat on truncated verbatim run");

    var bomb = CapnpPackedStream.TryUnpack([0x00, 0xFF], maxUnpackedBytes: 128);
    AssertTrue(bomb.TryGetError(out var bombErr) && bombErr is VfeError.CapnpFormat,
        "expected CapnpFormat on oversized zero-word run");

    var badLimit = CapnpPackedStream.TryUnpack([0x00, 0x00], maxUnpackedBytes: 0);
    AssertTrue(badLimit.TryGetError(out var limitErr) && limitErr is VfeError.InvalidOption { Code: "INVALID_OPTION" },
        "expected InvalidOption on non-positive maxUnpackedBytes");

    var unaligned = CapnpPackedStream.TryPack([1, 2, 3]);
    AssertTrue(unaligned.TryGetError(out var unalignedErr) && unalignedErr is VfeError.CapnpFormat,
        "expected CapnpFormat on unaligned TryPack input");

    var badReader = CapnpMessageReader.TryFromPacked([0x00, 0x00]);
    AssertTrue(badReader.TryGetError(out var readerErr) && readerErr is VfeError.CapnpFormat,
        "expected CapnpFormat on empty root segment");

    var missingUhdm = UhdmDatabase.TryLoad("/nonexistent/path/missing_999.uhdm");
    AssertTrue(missingUhdm.TryGetError(out var missingErr) && missingErr is VfeError.SourceRead,
        "expected SourceRead on missing .uhdm file");

    // Valid Cap'n Proto message with wrong UHDM format version (version 9999)
    var writer = new CapnpMessageWriter();
    int rootStart = writer.AllocateStruct(0, 1, 0);
    writer.SetUInt32(rootStart, 0, 9999u);
    var badVersion = UhdmDatabase.TryLoad(writer.ToPackedBytes());
    AssertTrue(badVersion.TryGetError(out var verErr) && verErr is VfeError.UhdmFormat { Code: "UHDM_FORMAT" },
        "expected UhdmFormat on unsupported UHDM version");
});

RunTest("railwayforge_end_to_end_pipeline_and_exhaustive_switch", () =>
{
    string tmpDir = Path.Combine(Path.GetTempPath(), $"vfe_rf_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpDir);
    try
    {
        string svPath = Path.Combine(tmpDir, "top.sv");
        string uhdmPath = Path.Combine(tmpDir, "out.uhdm");
        File.WriteAllText(svPath, """
            module rf_top #(parameter int W = 8) (
                input  logic [W-1:0] a,
                output logic [W-1:0] y
            );
                assign y = ~a;
            endmodule
            """);

        // Full zero-exception RailwayForge pipeline: TryFromFile -> ElaborateResult -> TrySave -> TryLoad
        var roundtrip = SyntaxTree.TryFromFile(svPath)
            .Bind(static tree => UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "rf_top" }))
            .Bind(uhdmPath, static (db, path) =>
                db.TrySave(path).TryGetError(out var saveErr)
                    ? (Result<UhdmDatabase, VfeError>)saveErr
                    : UhdmDatabase.TryLoad(path));

        AssertTrue(roundtrip.TryGetValue(out var reloadedDb, out var rtErr),
            $"expected full railway pipeline to succeed: {rtErr?.Message}");
        var top = reloadedDb!.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
        AssertEq(top.Name, "rf_top");

        // Elaboration error propagation (nonexistent top module)
        var missingTop = SyntaxTree.TryFromFile(svPath)
            .Bind(static tree => UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "does_not_exist" }));
        AssertTrue(missingTop.TryGetError(out var topErr) && topErr is VfeError.Elaboration { Code: "ELABORATION" },
            "expected Elaboration error for missing top module");

        // Exhaustive C# 15 switch over closed VfeError hierarchy (no wildcard needed)
        static string Classify(VfeError err) => err switch
        {
            VfeError.SourceRead => "src",
            VfeError.IncludeNotFound => "inc",
            VfeError.InvalidOption => "opt",
            VfeError.ParseFailed => "parse",
            VfeError.Elaboration => "elab",
            VfeError.CapnpFormat => "capnp",
            VfeError.UhdmFormat => "uhdm",
            VfeError.IoWrite => "io",
        };
        AssertEq(Classify(topErr!), "elab");
    }
    finally
    {
        Directory.Delete(tmpDir, recursive: true);
    }
});

RunTest("uhdm_veloformal_dual_frontend_parity_regressions", () =>
{
    var tree = ParseOk("""
        package parity_pkg;
            localparam logic [3:0][7:0] PACKED_LUT = {8'hD3, 8'hC2, 8'hB1, 8'hA0};
            localparam logic [7:0] ARR2D [0:1][0:1] = '{'{8'h11, 8'h22}, '{8'h33, 8'h44}};
            function automatic logic [7:0] xor5a(input logic [7:0] x);
                return x ^ 8'h5a;
            endfunction
        endpackage

        module parity_top (
            input  logic       clk,
            input  logic [1:0] sel,
            input  logic       r,
            input  logic       c,
            input  logic [7:0] a,
            output logic [7:0] packed_const_o,
            output logic [7:0] packed_dyn_o,
            output logic [7:0] arr_const_o,
            output logic [7:0] arr_dyn_o,
            output logic [7:0] fn_o,
            output logic [7:0] ones_o
        );
            import parity_pkg::*;
            localparam logic [7:0] ALL_ONES = '1;
            assign ones_o = ALL_ONES;
            assign packed_const_o = parity_pkg::PACKED_LUT[2];
            assign packed_dyn_o = parity_pkg::PACKED_LUT[sel];
            assign arr_const_o = ARR2D[1][0];
            assign arr_dyn_o = ARR2D[r][c];
            assign fn_o = xor5a(a);
        endmodule
        """);

    var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "parity_top" });
    AssertTrue(res.TryGetValue(out var db, out var err), $"unexpected elab error: {err?.Message}");
    var design = db!.Designs[0];
    AssertTrue(design.GetFieldList("AllPackages").Count >= 1, "expected parity_pkg in AllPackages");
    var pkg = design.GetFieldList("AllPackages").First(p => p.Name == "parity_pkg");
    AssertTrue(pkg.GetFieldList("Task_funcs").Any(f => f.Name == "xor5a"), "expected xor5a in AllPackages");

    var top = design.Many(UhdmVpi.UhdmtopModules)[0];
    var allOnes = top.GetFieldList("Param_assigns")
        .First(pa => pa.GetFieldRef("Lhs")?.Name == "ALL_ONES")
        .GetFieldRef("Rhs");
    AssertEq(allOnes?.GetFieldString("VpiValue"), "HEX:ff");

    // Unknown module instantiation must record an elaboration error via RailwayForge
    var badTree = ParseOk("""
        module bad_top (input logic a, output logic y);
            missing_sub u0 (.a(a), .y(y));
        endmodule
        """);
    var badRes = UhdmElaborator.ElaborateResult([badTree], new ElaborationOptions { TopModule = "bad_top" });
    AssertTrue(badRes.TryGetError(out var badErr) && badErr is VfeError.Elaboration,
        "expected Elaboration error on unknown module instantiation");
});

RunTest("uhdm_static_audit_fixes_regressions", () =>
{
    var tree = ParseOk("""
        module audit_fixes (
            input  logic [7:0]        a,
            input  logic signed [7:0] sa,
            input  logic [0:3][7:0]   asc_p,
            output logic [15:0]       w_cast,
            output logic signed [7:0] s_cast,
            output logic [7:0]        u_cast,
            output logic [7:0]        asc_elem0,
            output logic [7:0]        case_out,
            output logic [63:0]       ashr0_out,
            output logic [7:0]        mixed_out,
            output logic [7:0]        all_ones
        );
            localparam logic signed [63:0] NEG64 = 64'sh8000_0000_0000_0005;
            localparam logic signed [63:0] ASHR0 = NEG64 >>> 0;
            assign ashr0_out = ASHR0;

            localparam logic [7:0] MIXED = 4'sb1111 + 8'd0;
            assign mixed_out = MIXED;

            assign w_cast = 16'(a);
            assign s_cast = signed'(a);
            assign u_cast = unsigned'(sa);
            assign asc_elem0 = asc_p[0];
            assign all_ones = '1;

            always_comb begin
                case (a) inside
                    8'b1???_0000: case_out = 8'hAA;
                    default:      case_out = 8'h55;
                endcase
            end
        endmodule
        """);

    var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "audit_fixes" });
    AssertTrue(res.TryGetValue(out var db, out var err), $"unexpected elab error: {err?.Message}");
    var top = db!.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];

    bool foundAshr0 = false, foundMixed = false;
    foreach (var pa in top.GetFieldList("Param_assigns"))
    {
        string? name = pa.GetFieldRef("Lhs")?.Name;
        string? val = pa.GetFieldRef("Rhs")?.GetFieldString("VpiValue");
        if (name == "ASHR0") { AssertEq(val, "HEX:8000000000000005"); foundAshr0 = true; }
        if (name == "MIXED") { AssertEq(val, "HEX:f"); foundMixed = true; }
    }
    AssertTrue(foundAshr0 && foundMixed, "expected ASHR0 and MIXED params");

    int castOps = 0;
    bool sawWidthCast = false, sawSignedCast = false, sawUnsignedCast = false;
    foreach (var n in db.GetFactory(UhdmObjectType.Operation))
    {
        if (n.GetFieldInt("VpiOpType") == UhdmVpi.VpiCastOp)
        {
            castOps++;
            long? sz = n.GetFieldInt("VpiSize");
            if (sz == 16) sawWidthCast = true;
            else if (sz == -1 && n.GetFieldRef("Typespec") is { } ts)
            {
                if (ts.GetFieldBool("VpiSigned")) sawSignedCast = true;
                else sawUnsignedCast = true;
            }
        }
    }
    AssertEq(castOps, 3, "expected 3 VpiCastOp nodes");
    AssertTrue(sawWidthCast && sawSignedCast && sawUnsignedCast, "expected width, signed, and unsigned casts");

    bool sawAscSlice = false;
    foreach (var n in db.GetFactory(UhdmObjectType.PartSelect))
    {
        if (n.Name == "asc_p")
        {
            AssertEq(n.GetFieldRef("Left_range")?.GetFieldString("VpiValue"), "UINT:31");
            AssertEq(n.GetFieldRef("Right_range")?.GetFieldString("VpiValue"), "UINT:24");
            sawAscSlice = true;
        }
    }
    AssertTrue(sawAscSlice, "expected asc_p[0] PartSelect [31:24]");

    var cases = db.GetFactory(UhdmObjectType.CaseStmt);
    AssertEq(cases.Count, 1);
    AssertEq(cases[0].GetFieldInt("VpiCaseType"), (long)UhdmVpi.VpiCaseInside);

    bool sawUnsizedOne = db.GetFactory(UhdmObjectType.Constant).Any(n =>
        n.GetFieldString("VpiValue") == "BIN:1" &&
        n.GetFieldInt("VpiSize") == -1);
    AssertTrue(sawUnsizedOne, "expected '1 to emit BIN:1 with VpiSize = -1");
});

RunTest("uhdm_packed_struct_array_large_struct_and_bits_indexed_select", () =>
{
    var tree = ParseOk("""
        package parity_pkg;
            typedef struct packed {
                int unsigned exp_bits;
                int unsigned man_bits;
            } enc_t;

            localparam enc_t [0:1] ENCS = '{ '{8, 23}, '{11, 52} };

            function automatic int unsigned enc_w(input int unsigned idx);
                return ENCS[idx].exp_bits + ENCS[idx].man_bits + 1;
            endfunction

            typedef struct packed {
                logic [63:0][63:0] big_arr;
                bit                en_flag;
                int unsigned       hi_idx;
                int unsigned       lo_idx;
            } big_cfg_t;

            localparam big_cfg_t BIG_ZERO = big_cfg_t'(0);
        endpackage

        module parity_top #(
            parameter parity_pkg::big_cfg_t CFG = parity_pkg::BIG_ZERO,
            parameter int PAT = 8'b0000_0101,
            localparam int WIDTH = parity_pkg::enc_w(1),
            localparam int PBITS = $bits(PAT),
            localparam int SLICE_BITS = $bits(PAT[2:0])
        ) (
            input  logic [WIDTH-1:0]  fp_in,
            input  logic [31:0]       bus_in,
            output logic [PBITS-1:0]  pat_out,
            output logic              flag_out,
            output logic [7:0]        slice_out
        );
            localparam logic [15:0] IND = 16'h0201;
            assign pat_out = PBITS'(SLICE_BITS);
            always_comb begin
                if (CFG.en_flag)
                    flag_out = 1'b1;
                else
                    flag_out = 1'b0;
            end
            assign slice_out = bus_in[IND[0*8 +: 8]*8 +: 8];
        endmodule
        """);

    var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "parity_top" });
    AssertTrue(res.TryGetValue(out var db, out var err), $"unexpected elab error: {err?.Message}");
    var top = db!.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];

    var pmap = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var pa in top.GetFieldList("Param_assigns"))
    {
        if (pa.GetFieldRef("Lhs")?.Name is string k &&
            pa.GetFieldRef("Rhs")?.GetFieldString("VpiValue") is string v)
            pmap[k] = v;
    }
    AssertEq(pmap.GetValueOrDefault("WIDTH"), "INT:64");
    AssertEq(pmap.GetValueOrDefault("PBITS"), "INT:32");
    AssertEq(pmap.GetValueOrDefault("SLICE_BITS"), "INT:3");

    long? fpW = null;
    foreach (var v in top.Many(UhdmVpi.VpiVariables))
        if (v.Name == "fp_in") fpW = v.GetFieldInt("VpiSize");
    AssertEq(fpW, 64L);

    var ipsNodes = db.GetFactory(UhdmObjectType.IndexedPartSelect);
    AssertTrue(ipsNodes.Count > 0, "expected IndexedPartSelect node");
    var baseExpr = ipsNodes[0].GetFieldRef("Base_expr");
    AssertEq(baseExpr?.ObjectType, UhdmObjectType.Constant);
});

RunTest("uhdm_typedef_cast_width_and_default_clocking_disable", () =>
{
    var tree = ParseOk("""
        package cast_pkg;
            typedef enum logic [11:0] { CSR_MSTATUS = 12'h300 } csr_e;
        endpackage

        module sva_cast_top (
            input logic clk,
            input logic rstn,
            input logic [31:0] instr,
            input logic req,
            input logic gnt,
            output logic [6:0] op_out,
            output logic [11:0] csr_out
        );
            typedef enum logic [6:0] { OP_LUI = 7'h37 } op_e;
            assign op_out = op_e'(instr[6:0]);
            assign csr_out = cast_pkg::csr_e'(instr[31:20]);

            default clocking cb @(posedge clk); endclocking
            default disable iff (!rstn);

            a_inherit: assert property (req |-> gnt);
            a_override: assert property (@(negedge clk) disable iff (0) !rstn |=> !req);
        endmodule
        """);

    var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "sva_cast_top" });
    AssertTrue(res.TryGetValue(out var db, out var err), $"unexpected elab error: {err?.Message}");

    var castSizes = db!.GetFactory(UhdmObjectType.Operation)
        .Where(op => op.GetFieldInt("VpiOpType") == UhdmVpi.VpiCastOp)
        .Select(op => op.GetFieldInt("VpiSize"))
        .OrderBy(x => x)
        .ToList();
    AssertEq(castSizes.Count, 2);
    AssertEq(castSizes[0], 7L);
    AssertEq(castSizes[1], 12L);

    var top = db.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    var asserts = top.GetFieldList("Assertions");
    AssertEq(asserts.Count, 2);
    bool checkedInherit = false, checkedOverride = false;
    foreach (var a in asserts)
    {
        var ps = a.GetFieldRef("VpiProperty")!;
        var clkEv = ps.GetFieldRef("VpiClockingEvent");
        var disCond = ps.GetFieldRef("VpiDisableCondition");
        AssertTrue(clkEv is not null && disCond is not null, "default clocking and disable");
        var condNode = clkEv!.GetFieldRef("VpiCondition")!;
        long edgeOp = condNode.GetFieldInt("VpiOpType");
        if (a.Name == "a_inherit")
        {
            AssertEq(edgeOp, (long)UhdmVpi.VpiPosedgeOp);
            AssertTrue(disCond!.ObjectType != UhdmObjectType.Constant, "inherit !rstn");
            checkedInherit = true;
        }
        else if (a.Name == "a_override")
        {
            AssertEq(edgeOp, (long)UhdmVpi.VpiNegedgeOp);
            AssertEq(disCond!.ObjectType, UhdmObjectType.Constant);
            checkedOverride = true;
        }
    }
    AssertTrue(checkedInherit && checkedOverride, "both assertions checked");
});

RunTest("uhdm_sva_parameterized_delay_bound_and_disable", () =>
{
    var tree = ParseOk("""
        package sva_param_pkg;
            property max_stall_p(valid, ready, max_stall);
                valid |-> ##[0:max_stall] ready;
            endproperty
        endpackage

        module sva_param_top #(parameter int MAX_S = 4) (
            input logic clk,
            input logic rstn,
            input logic valid,
            input logic ready
        );
            import sva_param_pkg::*;
            default clocking cb @(posedge clk); endclocking
            default disable iff (!rstn);
            a_stall: assert property (max_stall_p(valid, ready, MAX_S));
        endmodule
        """);

    var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "sva_param_top" });
    AssertTrue(res.TryGetValue(out var db, out var err), $"unexpected elab error: {err?.Message}");

    var top = db!.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    var asserts = top.GetFieldList("Assertions");
    AssertEq(asserts.Count, 1);
    var ps = asserts[0].GetFieldRef("VpiProperty")!;
    AssertTrue(ps.GetFieldRef("VpiClockingEvent") is not null, "VpiClockingEvent");
    AssertTrue(ps.GetFieldRef("VpiDisableCondition") is not null, "VpiDisableCondition");

    bool foundMaxS = false;
    foreach (var rng in db.GetFactory(UhdmObjectType.Range))
    {
        var rn = rng.GetFieldRef("Right_expr");
        if (rn is not null && rn.ObjectType == UhdmObjectType.RefObj && rn.Name == "MAX_S")
        {
            var ag = rn.GetFieldRef("Actual_group");
            AssertTrue(ag is not null, "Actual_group");
            AssertEq(ag!.ObjectType, UhdmObjectType.Parameter);
            AssertEq(ag.GetFieldString("VpiName"), "MAX_S");
            var pexpr = ag.GetFieldRef("Expr");
            AssertTrue(pexpr is not null, "Parameter Expr");
            AssertEq(pexpr!.GetFieldString("VpiValue"), "INT:4");
            foundMaxS = true;
        }
    }
    AssertTrue(foundMaxS, "expected Range Right_expr RefObj MAX_S -> Parameter INT:4");
});

RunTest("uhdm_corpus_400_parity_regressions", () =>
{
    var tree = SyntaxTree.FromText("""
        typedef struct packed {
            logic select;
            logic [3:0] tag;
        } pkt_t;

        typedef struct packed {
            bit BUILD_AHB_LITE;
            int VAL;
        } cfg_t;

        typedef union packed {
            logic [11:0] address;
            logic [11:0] raw;
        } csr_u_t;

        typedef struct packed {
            pkt_t [3:0] pkts_q;
        } csr_probe_t;

        typedef struct packed {
            int unsigned w;
        } sub_cfg_t;

        typedef struct packed {
            int unsigned XLEN;
            sub_cfg_t    sub;
        } full_cfg_t;

        function automatic full_cfg_t build_cfg(cfg_t u);
            full_cfg_t cfg;
            cfg.XLEN = u.VAL;
            cfg.sub.w = u.BUILD_AHB_LITE ? 16 : 8;
            return cfg;
        endfunction

        function automatic logic [2:0] f_Enc8to3;
            input logic [7:0] Dec_value;
            logic [2:0] Enc_value;
            Enc_value[0] = Dec_value[1] | Dec_value[3] | Dec_value[5] | Dec_value[7];
            Enc_value[1] = Dec_value[2] | Dec_value[3] | Dec_value[6] | Dec_value[7];
            Enc_value[2] = Dec_value[4] | Dec_value[5] | Dec_value[6] | Dec_value[7];
            return Enc_value[2:0];
        endfunction

        module child_cfg #(
            parameter cfg_t cfg = '{BUILD_AHB_LITE: 1'b0, VAL: 1}
        ) (
            output logic ahb_en
        );
            assign ahb_en = cfg.BUILD_AHB_LITE;
        endmodule

        module child_gen (
            output logic [3:0] o
        );
            assign o = 4'hA;
        endmodule

        module parity400_top #(
            parameter int N_ZERO = 0,
            parameter cfg_t USER_CFG = '{BUILD_AHB_LITE: 1'b1, VAL: 64},
            parameter full_cfg_t BUILT_CFG = build_cfg(USER_CFG)
        ) (
            input  pkt_t [1:0] pkts,
            input  csr_u_t     csr_addr,
            input  csr_probe_t csr_probe,
            input  logic [7:0] dec_in,
            input  logic       sel,
            output logic       sel0_out,
            output logic [3:0] tag1_out,
            output logic [11:0] csr_addr_out,
            output logic [3:0] probe_tag_out,
            output logic [BUILT_CFG.XLEN-1:0] cfg_xlen_out,
            output logic [BUILT_CFG.sub.w-1:0] cfg_sub_out,
            output logic [7:0] mem_out,
            output logic [7:0] mem2_out,
            output logic       ahb_out,
            output logic [2:0] enc_out,
            output logic [3:0] gen_reg_out
        );
            logic [1:0][7:0] mem_read[N_ZERO];
            logic [1:0][7:0] mem2[2];
            assign mem_out  = mem_read[sel][0];
            assign mem2_out = mem2[sel][sel];
            assign sel0_out = pkts[0].select;
            assign tag1_out = pkts[1].tag;
            assign csr_addr_out = csr_addr.address;
            assign probe_tag_out = csr_probe.pkts_q[2].tag;
            assign cfg_xlen_out = BUILT_CFG.XLEN;
            assign cfg_sub_out  = BUILT_CFG.sub.w;
            assign enc_out  = f_Enc8to3(dec_in);

            localparam cfg_t PARENT_CFG = '{BUILD_AHB_LITE: 1'b1, VAL: 7};
            child_cfg #(.cfg(PARENT_CFG)) u_child (.ahb_en(ahb_out));

            generate
                wire [3:0] gen_reg_w;
                if (1) begin
                    child_gen u_gen (.o(gen_reg_w));
                end
            endgenerate
            logic [3:0][70:0] wb_dout_way_pre;
            always_comb begin
                wb_dout_way_pre[3:0] = '0;
                wb_dout_way_pre[2][70:0] |= 71'h5;
            end
            assign gen_reg_out = gen_reg_w;
        endmodule
        """);

    var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "parity400_top" });
    AssertTrue(res.TryGetValue(out var db, out var err), $"unexpected elab error: {err?.Message}");

    var design = db!.Designs[0];
    bool foundCuFn = false;
    foreach (var fn in design.GetFieldList("Task_funcs"))
        if (fn.GetFieldString("VpiName") == "f_Enc8to3") foundCuFn = true;
    AssertTrue(foundCuFn, "expected $unit function f_Enc8to3 in Design.Task_funcs");

    bool foundCallBound = false;
    foreach (var fc in db.GetFactory(UhdmObjectType.FuncCall))
    {
        if (fc.GetFieldString("VpiName") == "f_Enc8to3")
        {
            AssertTrue(fc.GetFieldRef("Function") is not null, "expected FuncCall.Function bound");
            foundCallBound = true;
        }
    }
    AssertTrue(foundCallBound, "expected FuncCall f_Enc8to3");

    bool foundMemRanges = false;
    foreach (var av in db.GetFactory(UhdmObjectType.ArrayVar))
    {
        if (av.GetFieldString("VpiName") == "mem_read")
        {
            AssertTrue(av.GetFieldList("Ranges").Count > 0, "expected mem_read Ranges");
            foundMemRanges = true;
        }
    }
    AssertTrue(foundMemRanges, "expected ArrayVar mem_read");

    bool foundMemPs = false;
    foreach (var ps in db.GetFactory(UhdmObjectType.PartSelect))
    {
        if (ps.GetFieldRef("Actual_group") is { } ag &&
            ag.ObjectType == UhdmObjectType.BitSelect &&
            ag.GetFieldString("VpiName") == "mem_read")
        {
            foundMemPs = true;
        }
    }
    AssertTrue(foundMemPs, "expected mem_read[sel][0] -> PartSelect(BitSelect(mem_read))");

    bool foundMem2Ips = false;
    foreach (var ips in db.GetFactory(UhdmObjectType.IndexedPartSelect))
    {
        if (ips.GetFieldRef("Actual_group") is { } ag &&
            ag.ObjectType == UhdmObjectType.BitSelect &&
            ag.GetFieldString("VpiName") == "mem2")
        {
            foundMem2Ips = true;
        }
    }
    AssertTrue(foundMem2Ips, "expected mem2[sel][sel] -> IndexedPartSelect(BitSelect(mem2))");

    foreach (var ro in db.GetFactory(UhdmObjectType.RefObj))
    {
        string nm = ro.GetFieldString("VpiName");
        AssertTrue(nm.Length > 0, "unexpected empty VpiName RefObj");
        AssertTrue(nm != "select" && nm != "tag", "pkts/pkts_q field access should lower to PartSelect");
    }
    bool hasUnionAddrHp = false;
    foreach (var hp in db.GetFactory(UhdmObjectType.HierPath))
    {
        AssertTrue(hp.GetFieldString("VpiName") != "cfg.BUILD_AHB_LITE", "expected folded cfg.BUILD_AHB_LITE");
        var elems = hp.GetFieldList("Path_elems");
        if (elems.Count == 2 &&
            elems[0].GetFieldString("VpiName") == "csr_addr" &&
            elems[1].GetFieldString("VpiName") == "address" &&
            elems[1].GetFieldRef("Actual_group") is not null)
        {
            hasUnionAddrHp = true;
        }
    }
    bool hasProbeElem2Ps = false;
    foreach (var ps in db.GetFactory(UhdmObjectType.PartSelect))
    {
        var lv = ps.GetFieldRef("Left_range")?.GetFieldString("VpiValue");
        var rv = ps.GetFieldRef("Right_range")?.GetFieldString("VpiValue");
        if (lv == "UINT:14" && rv == "UINT:10") hasProbeElem2Ps = true;
    }
    AssertTrue(hasProbeElem2Ps, "expected csr_probe.pkts_q[2] to slice [14:10] PartSelect");
    AssertTrue(hasUnionAddrHp, "expected csr_addr.address packed union HierPath with bound TypespecMember");

    var topMod = design.GetFieldList("TopModules")[0];
    bool hasGenNet = false;
    foreach (var nn in topMod.GetFieldList("Nets"))
        if (nn.GetFieldString("VpiName") == "gen_reg_w" && nn.GetFieldInt("VpiSize") == 4) hasGenNet = true;
    AssertTrue(hasGenNet, "expected GenerateRegion net gen_reg_w on top module Nets");
    foreach (var ro in db.GetFactory(UhdmObjectType.RefObj))
        if (ro.GetFieldString("VpiName") == "gen_reg_w")
            AssertTrue(ro.GetFieldRef("Actual_group") is not null, "expected gen_reg_w RefObj bound");
    bool cfgXlenOk = false, cfgSubOk = false;
    foreach (var lv in db.GetFactory(UhdmObjectType.LogicVar))
    {
        if (lv.GetFieldString("VpiName") == "cfg_xlen_out" && lv.GetFieldInt("VpiSize") == 64) cfgXlenOk = true;
        if (lv.GetFieldString("VpiName") == "cfg_sub_out" && lv.GetFieldInt("VpiSize") == 16) cfgSubOk = true;
    }
    AssertTrue(cfgXlenOk, "expected BUILT_CFG.XLEN == 64 on cfg_xlen_out");
    AssertTrue(cfgSubOk, "expected BUILT_CFG.sub.w == 16 on cfg_sub_out");
    bool hasWbScaledPs = false;
    foreach (var ps in db.GetFactory(UhdmObjectType.PartSelect))
    {
        if (ps.GetFieldString("VpiName") == "wb_dout_way_pre")
        {
            var lv = ps.GetFieldRef("Left_range")?.GetFieldString("VpiValue");
            var rv = ps.GetFieldRef("Right_range")?.GetFieldString("VpiValue");
            if (lv == "UINT:283" && rv == "UINT:0") hasWbScaledPs = true;
        }
    }
    AssertTrue(hasWbScaledPs, "expected wb_dout_way_pre[3:0] to scale to PartSelect [283:0]");
});

RunTest("negative_index_roundtrip", () =>
{
    var tree = SyntaxTree.FromText("module top; logic [-1:-6] bits; initial bits[-5]=1; endmodule");
    var result = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "top" });
    AssertTrue(result.TryGetValue(out var db, out var error), $"negative select: {error?.Message}");
    var select = UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.BitSelect).Single();
    AssertEq(select.GetFieldRef("VpiIndex")!.GetFieldString("VpiValue"), "INT:-5");
});

RunTest("formal_defaults_roundtrip", () =>
{
    var tree = SyntaxTree.FromText("module top; function int f(int a, int b=42, int c=0); return a+b+c; endfunction endmodule");
    var result = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "top" });
    AssertTrue(result.TryGetValue(out var db, out var error), $"formals: {error?.Message}");
    var ports = UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.IoDecl).ToArray();
    AssertTrue(ports.Length == 3, "three formals");
    foreach (var io in ports)
        AssertTrue((io.GetFieldRef("Expr") is not null) == (io.GetFieldString("VpiName") != "a"),
            "explicit zero differs from absent default");
});

RunTest("explicit_field", () =>
{
    var tree=SyntaxTree.FromText("class E; int x; endclass module t; E e; int x,ok; initial ok=e.randomize(x) with { x>3 && x<22; }; endmodule");
    var wrong=SyntaxTree.FromText("class E; int x; endclass module t; E e; int x,ok; initial ok=e.randomize(x) with { x>3 && x<8'dx; }; endmodule");
    var bad=UhdmElaborator.ElaborateResult([wrong],new ElaborationOptions { TopModule="t" });
    AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT"),"reject malformed bound");
    var g=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var block=g.GetFactory(UhdmObjectType.MethodFuncCall).Single().GetFieldRef("With")!;
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.object.field.1");
    var ops=block.GetFieldList("Constraint_items");
    AssertEq(ops.Count,2);
    var pair=ops[0].GetFieldList("Operands");
    AssertEq(pair[0].Name,"x");
    AssertTrue(pair[0].GetFieldRef("Actual_group")==null,"receiver field");
    AssertEq(pair[1].GetFieldString("VpiValue"),"INT:3");
    AssertEq(pair[1].GetFieldInt("VpiSize"),32L);
    AssertEq(ops[1].GetFieldList("Operands")[0].Name,"x");
});

RunTest("decimal_exclusion", () =>
{
    var tree=SyntaxTree.FromText("class E; rand int x,y,z; endclass module t; E e; int y,ok; initial ok=e.randomize() with { x!=1000; x==1; }; endmodule");
    var wrong=SyntaxTree.FromText("class E; rand int x,y,z; endclass module t; E e; int y,ok; initial ok=e.randomize() with { x!=1000; soft w==1; }; endmodule");
    var bad=UhdmElaborator.ElaborateResult([wrong],new ElaborationOptions { TopModule="t" });
    AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT"),"reject undeclared conjunct");
    AssertGeneral("class E; rand int x,y,z; endclass module t; E e; int ok; initial ok=e.randomize() with { x!=1000; soft x==1; }; endmodule");
    var g=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var block=g.GetFactory(UhdmObjectType.MethodFuncCall).Single().GetFieldRef("With")!;
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.hard_intervals.4");
    var ops=block.GetFieldList("Constraint_items");
    AssertEq(ops.Count,2);
    var pair=ops[0].GetFieldList("Operands");
    AssertEq(pair[0].Name,"x");
    AssertTrue(pair[0].GetFieldRef("Actual_group")==null,"receiver field");
    AssertEq(pair[1].GetFieldString("VpiValue"),"INT:1000");
    AssertEq(pair[1].GetFieldInt("VpiSize"),32L);
    AssertEq(ops[1].GetFieldList("Operands")[0].Name,"x");
});

RunTest("alignment_declarations_and_pins", () =>
{
    const string source="""
        class Req;
          localparam int W = 39;
          typedef logic [W-1:0] line_t;
          typedef enum { A, B, C } kind_t;
          rand line_t addr;
          rand bit [3:0] n;
          rand kind_t kind;
          constraint rule { kind inside {A, B} -> addr % (1 << n) == 0; }
        endclass
        module t; Req q; int ok;
          initial ok=q.randomize() with { kind == Req::B; n == 4; };
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions { TopModule="t" });
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "alignment");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single();
    var fields=cls.GetFieldList("Variables");
    AssertEq(fields.Single(f=>f.Name=="addr").GetFieldInt("VpiSize"),39);
    AssertEq(fields.Single(f=>f.Name=="n").GetFieldInt("VpiSize"),4);
    var rule=cls.GetFieldList("Constraints").Single();
    AssertEq(rule.GetFieldList("Attributes").Single().Name,"vfe.alignment.1");
    var terms=rule.GetFieldList("Constraint_items").Single().GetFieldList("Operands");
    var label=terms[0].GetFieldList("Operands")[2].GetFieldRef("Actual_group");
    var modulo=terms[1].GetFieldList("Operands")[0];
    AssertEq(modulo.GetFieldInt("VpiOpType"),UhdmVpi.VpiModOp);
    var shift=modulo.GetFieldList("Operands")[1];
    AssertEq(shift.GetFieldInt("VpiOpType"),UhdmVpi.VpiLShiftOp);
    AssertEq(shift.GetFieldList("Operands")[1].Name,"n");
    var pin=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single().GetFieldRef("With")!;
    AssertTrue(label?.Name=="B" && label==pin.GetFieldList("Constraint_items")[0]
        .GetFieldList("Operands")[1].GetFieldRef("Actual_group"),"guard and pin must share enum identity");
    foreach (var (before,after) in new[]{("1 <<","2 <<"),("== 0","== 1"),("<< n","<< (n+1)"),("1 <<","1 >>")})
        AssertGeneral(source.Replace(before,after),after);
    foreach (var mutant in new[] { source.Replace("Req::B","Req::Missing"),source.Replace("A, B}","A, Missing}") })
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(mutant)],new ElaborationOptions { TopModule="t" });
        AssertTrue(!bad.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED"),mutant);
    }
});

RunTest("nested_constraint_bindings", () =>
{
    var tree=SyntaxTree.FromText("""
        class Outer;
          class Child; rand int x; endclass
          rand Child c;
          rand int y;
          constraint agree { c.x==y; }
        endclass
        module t; Outer o; int ok;
          initial ok=o.randomize() with { c.x==32'hA5; };
        endmodule
        """);
    var result=UhdmElaborator.ElaborateResult([tree],new ElaborationOptions { TopModule="t" });
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "nested class");
    var g=UhdmDatabase.Load(db!.ToPackedBytes());
    var outer=g.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="Outer");
    var handle=outer.GetFieldList("Variables").Single(f=>f.Name=="c");
    AssertEq(handle.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!.Name,"Outer::Child");
    var rule=outer.GetFieldList("Constraints").Single();
    var inline=g.GetFactory(UhdmObjectType.MethodFuncCall).Single().GetFieldRef("With")!;
    foreach (var block in new[] {rule,inline})
    {
        AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.object_graph.1");
        var path=block.GetFieldList("Constraint_items").Single().GetFieldList("Operands")[0];
        AssertEq(path.ObjectType,UhdmObjectType.HierPath);
        AssertEq(string.Join(".",path.GetFieldList("Path_elems").Select(p=>p.Name)),"c.x");
    }
    foreach (var extra in new[] { "c.x==32'hx;", "c.missing==3;" })
    {
        var bad=SyntaxTree.FromText("class C; rand int x; endclass class P; rand C c; endclass "+
            "module t; P p; int ok; initial ok=p.randomize() with { c.x==4; "+extra+" }; endmodule");
        var rejected=UhdmElaborator.ElaborateResult([bad],new ElaborationOptions { TopModule="t" });
        AssertTrue(!rejected.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT"),extra);
    }
    AssertGeneral("class C; rand int x; endclass class P; rand C c; endclass module t; P p; int ok; initial ok=p.randomize() with { c.x==4; soft c.x==3; }; endmodule");
});

RunTest("random_unpacked_types",()=>
{
    // IEEE 1800-2023 18.4.
    const string source="typedef union { int a; int b; } U; typedef union packed { int a; int b; } V; typedef struct { int a; } S; "+
        "class C; MEMBER x; endclass module t; C c; int ok; initial ok=c.randomize(); endmodule";
    foreach (var (member,legal) in new[] { ("rand U",false),("randc U",false),("randc S",false),("rand S",true),("rand V",true),("U",true) })
    {
        var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("MEMBER",member),"types.sv")],new ElaborationOptions { TopModule="t" });
        bool accepted=result.TryGetValue(out _,out var error);
        AssertTrue(accepted==legal && (legal || error!.Message.Contains("VFE_RANDOM_TYPE types.sv:1")),member);
    }
});

RunTest("real_members_and_literals_are_binary64_not_integer_fallbacks", () =>
{
    const string source="""
        class Sample; rand real value; endclass
        module t;
          Sample s;
          realtime stamp;
          initial begin s=new; stamp=1_0.5e-1; if (s.value < 0.4) $stop; end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "real");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var vars=graph.GetFactory(UhdmObjectType.RealVar);
    AssertEq(vars.Count,2);
    foreach(var v in vars)
    {
        AssertEq(v.GetFieldInt("VpiSize"),64L);
        AssertEq(v.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.ObjectType,UhdmObjectType.RealTypespec);
    }
    var real=graph.GetFactory(UhdmObjectType.Constant).Where(c=>c.GetFieldInt("VpiConstType")==UhdmVpi.VpiRealConst)
        .ToDictionary(c=>c.GetFieldString("VpiDecompile"),c=>c.GetFieldString("VpiValue"));
    AssertEq(real["1_0.5e-1"],"REAL:1.05");
    AssertEq(real["0.4"],"REAL:0.4");
    var srRes=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("rand real","shortreal"))],new ElaborationOptions {TopModule="t"});
    AssertTrue(srRes.TryGetValue(out var srDb,out var srErr),srErr?.Message ?? "shortreal");
    var srGraph=UhdmDatabase.Load(srDb!.ToPackedBytes());
    var srVar=srGraph.GetFactory(UhdmObjectType.ShortRealVar).Single();
    AssertEq(srVar.GetFieldInt("VpiSize"),32L);
    AssertEq(srVar.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.ObjectType,UhdmObjectType.ShortRealTypespec);
    var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("0.4","1.0e999"))],new ElaborationOptions {TopModule="t"});
    AssertTrue(!bad.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED"),"unsupported real accepted");
});

RunTest("interface_view_binds_imports_and_member_width", () =>
{
    const string source="""
        interface Bus;
          int v;
          function int get(input int n); return v+n; endfunction
          modport mp(input v, import get);
        endinterface
        class Packet; bit [12:0] data; endclass
        module peer(Bus.mp b);
          Packet handle;
          localparam int width=$bits(handle.data);
          initial if (b.get(1)!=2) $stop;
        endmodule
        module t; Bus x(); peer u(.b(x.mp)); endmodule
        """;
    var r=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"view.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(r.TryGetValue(out var db,out var why),why?.Message ?? "view");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var call=graph.GetFactory(UhdmObjectType.FuncCall).Single(n=>n.Name=="get");
    AssertEq(call.GetFieldRef("Function")!.Parent!.Name,"x");
    AssertEq(graph.GetFactory(UhdmObjectType.Parameter).Single(p=>p.Name=="width").GetFieldString("VpiValue"),"INT:13");
    var bad=source.Replace("input v, import get","input v");
    var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"bad.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(!check.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_INTERFACE_CALL"),"hidden method");
});

RunTest("foreach_tracks_per_iteration_shrink_and_signed_sparse_keys", () =>
{
    const string source="""
        module t;
          int q[$], a[], fixed_axis[4], m[int];
          initial begin
            m='{-4:1, 37:9};
            foreach(q[i]) q.delete(i);
            foreach(a[i]) a.delete();
            foreach(fixed_axis[i]) fixed_axis[i]=i;
            foreach(m[i]) m.delete(i);
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "foreach");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var loops=graph.GetFactory(UhdmObjectType.ForStmt);
    AssertEq(loops.Count(),4);
    var snapshots=loops.SelectMany(n=>n.GetFieldList("Variables")).Where(n=>n.Name=="$foreach_size").ToArray();
    AssertEq(snapshots.Length,2);
    foreach (var snapshot in snapshots)
    {
        var loop=snapshot.Parent!;
        var save=loop.GetFieldRef("VpiStmt")!.GetFieldList("Stmts").First();
        AssertTrue(save.GetFieldRef("Lhs")!.GetFieldRef("Actual_group")==snapshot,"wrong extent target");
        var step=loop.GetFieldRef("VpiForIncStmt")!.GetFieldRef("Rhs")!.GetFieldList("Operands").Last();
        AssertEq(step.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiGeOp);
        AssertTrue(step.GetFieldList("Operands").Last().GetFieldRef("Actual_group")==snapshot,"wrong loop extent");
    }
    var duplicate=source.Replace("37:9","32'hfffffffc:9");
    var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(duplicate)],new ElaborationOptions {TopModule="t"});
    AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_MAP_PATTERN"),
        "duplicate signed key was accepted");
});

RunTest("class_handle_tables_preserve_specializations_and_map_formals", () =>
{
    const string source="""
        class A; int tag=1; endclass
        class B; int tag=2; endclass
        class Dict #(type H=A);
          H slots[int];
        endclass
        class Box #(type T=int); T payload; endclass
        class Snapshot;
          typedef int entries_t[string];
          entries_t stored;
          function new(entries_t input_map);
            stored=input_map;
          endfunction
        endclass
        module t;
          typedef A table_t[string];
          typedef A queue_t[$];
          Dict x;
          Dict #(B) y;
          Box #(table_t) one;
          Box #(queue_t) two;
          Snapshot s;
          initial s=new('{"key":42});
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"handles.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "handles");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var arrays=graph.GetFactory(UhdmObjectType.ArrayVar);
    var targets=arrays.Where(n=>n.Name=="slots").Select(n=>n.GetFieldList("Variables").Single()
        .GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!.Name).Order();
    AssertEq(string.Join(",",targets),"A,B");
    var boxes=arrays.Where(n=>n.Name=="payload").Select(n=>n.GetFieldInt("VpiArrayType")).Order();
    AssertEq(string.Join(",",boxes),string.Join(",",new[]{UhdmVpi.VpiAssocArray,UhdmVpi.VpiQueueArray}.Order()));
    var arguments=graph.GetFactory(UhdmObjectType.TypeParameter).Select(n=>n.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!)
        .Where(n=>n.ObjectType==UhdmObjectType.ArrayTypespec).Select(n=>n.GetFieldInt("VpiArrayType")).Order();
    AssertEq(string.Join(",",arguments),string.Join(",",boxes));
    var broken=source.Replace("\"key\":42","\"key\":42,\"key\":5");
    var negative=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(broken)],new ElaborationOptions {TopModule="t"});
    AssertTrue(!negative.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_UNSUPPORTED_MAP_PATTERN"),"duplicate constructor keys");
    var formal=graph.GetFactory(UhdmObjectType.IoDecl).Single(n=>n.Name=="input_map");
    AssertEq(formal.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.Name,"assoc_string");
    var ctor=graph.GetFactory(UhdmObjectType.FuncCall).Single(n=>n.Name=="new");
    var items=ctor.GetFieldList("Tf_call_args").Single().GetFieldList("Operands");
    AssertEq(items.Count,2);
    AssertEq(items[0].GetFieldString("VpiValue"),"STRING:key");
});

RunTest("record_projections_bind_the_iterator_and_forbid_wildcard_indices", () =>
{
    const string source="""
        module t;
          typedef struct {int x,y;} point;
          function automatic int measure(point p);
            return p.x*p.x+p.y*p.y;
          endfunction
          initial begin
            point typed[int];
            automatic point loose[*]='{"a":point'{1,2},"b":point'{2,4}};
            int ix[$];
            int total;
            ix=typed.unique_index(p) with (p.x+p.y);
            total=loose.sum with (measure(item));
            total=loose.sum with (measure(item) inside {5,20});
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"iterator.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "iterator");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var calls=graph.GetFactory(UhdmObjectType.MethodFuncCall).Where(c=>c.GetFieldRef("With")!=null).ToArray();
    AssertEq(calls.Length,3);
    var map=graph.GetFactory(UhdmObjectType.ArrayVar).Single(n=>n.Name=="loose");
    AssertEq(map.GetFieldRef("Expr")!.GetFieldList("Operands").Count,4);
    var locator=calls.Single(c=>c.Name=="unique_index");
    foreach (var field in locator.GetFieldRef("With")!.GetFieldList("Operands"))
    {
        AssertEq(field.ObjectType,UhdmObjectType.PartSelect);
        AssertTrue(field.GetFieldRef("Actual_group")!.GetFieldRef("Actual_group")!.Parent==locator,"iterator lost");
    }
    foreach (var bad in new[]{"loose.unique_index(p) with (p.x)","loose.map(p) with (p.index)","typed.unique_index(p) with (p.z)"})
    {
        var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("typed.unique_index(p) with (p.x+p.y)",bad))],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!check.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_UNSUPPORTED_ARRAY_METHOD"),"accepted "+bad);
    }
});

RunTest("static_enum_map_uses_the_declaring_enum", () =>
{
    const string source="""
        class Labels;
          typedef enum int {Low=-3, High=9, Next} code_t;
          typedef enum int {Wrong=42} foreign_t;
          static string names[code_t]='{Low:"low",Next:"next",High:"high"};
        endclass
        module t; Labels obj; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"names.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "enum map");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var map=graph.GetFactory(UhdmObjectType.ArrayVar).Single(n=>n.Name=="names");
    AssertTrue(!map.GetFieldBool("VpiAutomatic"),"instance storage");
    var key=map.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Index_typespec")!.GetFieldRef("Actual_typespec")!;
    AssertEq(key.Name,"code_t");
    AssertEq(string.Join(",",map.GetFieldRef("Expr")!.GetFieldList("Operands").Select(n=>n.GetFieldString("VpiValue"))),
        "INT:-3,STRING:low,INT:10,STRING:next,INT:9,STRING:high");
    var missing=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("High=9","High=missing"),"missing.sv")],
        new ElaborationOptions {TopModule="t"});
    AssertTrue(!missing.TryGetValue(out _,out var problem) && problem!.Message.Contains("VFE_UNRESOLVED_ENUM_VALUE"),"fabricated ordinal");
    foreach (var replacement in new[]{"Wrong","High","unknown"})
    {
        var invalid=source.Replace("Next:",replacement+":");
        var negative=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(invalid,"bad.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!negative.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_UNSUPPORTED_MAP_PATTERN"),"accepted "+replacement);
    }
});

RunTest("wildcard_maps_preserve_key_identity_initializer_and_default", () =>
{
    const string source="""
        module t;
          initial begin
            typedef string names_t[*];
            static names_t a='{default:"absent","AB":"word",8'shff:"byte"};
            static string b[*]='{79'h4343:"pair"};
            a[16'h4142]=b["CC"];
            if (!a.exists("AB")) $stop;
            a.delete("AB");
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"dict.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "wildcard");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var maps=graph.GetFactory(UhdmObjectType.ArrayVar).ToArray();
    AssertEq(maps.Length,2);
    foreach (var map in maps)
    {
        var spec=map.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
        AssertEq(spec.Name,"assoc_wildcard");
        AssertTrue(spec.GetFieldRef("Index_typespec")==null,"invented key type");
        var items=map.GetFieldRef("Expr")!.GetFieldList("Operands");
        AssertEq(items.Count,map.Name=="a" ? 5 : 2);
        AssertEq(Convert.ToUInt64(items[0].GetFieldString("VpiValue")[4..],16),map.Name=="a" ? 0x4142UL : 0x4343UL);
        if (map.Name=="a")
        {
            AssertEq(Convert.ToUInt64(items[2].GetFieldString("VpiValue")[4..],16),255UL);
            AssertEq(items[4].GetFieldRef("Pattern")!.GetFieldString("VpiValue"),"STRING:absent");
        }
    }
    foreach (var bad in new[]{"16'h4142","8'hxz","80'h10000000000000000","default"})
    {
        var broken=source.Replace("8'shff",bad);
        var negative=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(broken,"bad.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!negative.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_UNSUPPORTED_MAP_PATTERN"),"accepted "+bad);
    }
});

RunTest("nested_interface_expands_cells_and_resolves_qualified_indices", () =>
{
    const string source="""
        interface sub #(parameter W=3); logic [W-1:0] data; endinterface
        interface bundle; sub #(9) inner(); endinterface
        module peer(bundle b[2][2]); endmodule
        module holder; bundle cells[2][2](); peer u(cells); endmodule
        module t;
          holder h();
          int x;
          initial x=h.cells[1][0].inner.data;
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"nested.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "nested");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var ports=graph.GetFactory(UhdmObjectType.Port).ToArray();
    AssertEq(ports.Length,4);
    var p=ports.Single(n=>n.Name=="b[1][0].inner.data");
    AssertEq(p.GetFieldRef("Low_conn")!.GetFieldRef("Actual_group")!.GetFieldInt("VpiSize"),9L);
    var path=p.GetFieldRef("High_conn")!.GetFieldList("Path_elems");
    AssertEq(string.Join("/",path.Select(n=>n.Name)),"cells[1][0]/inner/data");
    AssertTrue(graph.GetFactory(UhdmObjectType.HierPath).Any(n=>
        string.Join("/",n.GetFieldList("Path_elems").Select(k=>k.Name))=="h/cells[1][0]/inner/data"),"qualified indices");
});

RunTest("enum_initializer_preserves_values_and_rejects_storage", () =>
{
    const string source="""
        module t;
          typedef enum int {A=7,B,C=15} code_t;
          int dynamicValue;
          const int table_data[2][2]='{'{A,B},'{C,A}};
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"labels.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "labels");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var pattern=graph.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="table_data").GetFieldRef("Expr")!;
    var actual=pattern.GetFieldList("Operands").Select(n=>n.GetFieldString("VpiValue"));
    AssertEq(string.Join(",",actual),"INT:7,INT:8,INT:15,INT:7");
    var bad=source.Replace("C,A","C,unknownName");
    var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"bad.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(!check.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_UNSUPPORTED_ARRAY_INITIALIZER"),"accepted unknownName");
    // Another variable is a legal initial value (6.8). It is read when the simulation starts.
    var live=ElabOk(source.Replace("C,A","C,dynamicValue"),"live.sv");
    AssertTrue(live.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="table_data").GetFieldRef("Expr")!
        .GetFieldList("Operands").SelectMany(row=>row.GetFieldList("Operands")).Any(n=>n.Name=="dynamicValue"),"lost dynamicValue");
});

RunTest("hierarchical_array_keeps_child_storage_identity", () =>
{
    const string source="""
        module store; int data[2][3]; endmodule
        module relay; store s(); endmodule
        module t;
          store a(); relay b();
          int i,j,x;
          initial x=a.data[i][j] + b.s.data[j][i];
        endmodule
        """;
    var r=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"hier.sv")],new ElaborationOptions {TopModule="t",FlattenMultidimArrays=true});
    AssertTrue(r.TryGetValue(out var db,out var why),why?.Message ?? "hierarchy");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var selects=graph.GetFactory(UhdmObjectType.BitSelect)
        .Where(n=>n.GetFieldRef("Actual_group")?.ObjectType==UhdmObjectType.ArrayVar).ToArray();
    AssertEq(selects.Length,2);
    AssertEq(selects[0].GetFieldRef("Actual_group")!.Parent!.Name,"a");
    AssertEq(selects[1].GetFieldRef("Actual_group")!.Parent!.Name,"s");
    foreach (var id in graph.GetFactory(UhdmObjectType.RefObj).Where(n=>n.Name is "i" or "j"))
        AssertEq(id.GetFieldRef("Actual_group")!.Parent!.Name,"t");
});

RunTest("interface_shape_preserves_all_axes", () =>
{
    const string source="""
        interface bus; int v; endinterface
        module peer(interface cells[2][3]); endmodule
        module t; bus grid[2][3](); peer u(grid); endmodule
        """;
    var r=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"shape.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(r.TryGetValue(out var db,out var why),why?.Message ?? "shape");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var ports=graph.GetFactory(UhdmObjectType.Port).ToArray();
    AssertEq(ports.Length,6);
    for (int i=0;i<2;i++)
    for (int j=0;j<3;j++)
    {
        var p=ports.Single(p=>p.Name==$"cells[{i}][{j}].v");
        AssertEq(p.GetFieldRef("High_conn")!.GetFieldString("VpiFullName"),$"grid[{i}][{j}].v");
    }
    foreach (var dims in new[]{"[6]","[3][2]","[256][256]","[2][0]"})
    {
        var bad=source.Replace("grid[2][3]","grid"+dims);
        var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"bad.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!check.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_INTERFACE_SHAPE"),"accepted "+bad);
    }
});

RunTest("interface_positional_arity_counts_nodes", () =>
{
    const string source="""
        interface Bus;
          function automatic int pair(input int a,input int b);
            return a*10+b;
          endfunction
          task automatic write_pair(input int a,input int b);
          endtask
        endinterface
        module sink(interface p);
          int y;
          initial begin
            y=p.pair(4,7);
            p.write_pair(8,9);
          end
        endmodule
        module t; Bus bus(); sink s(bus); endmodule
        """;
    var options=new ElaborationOptions {TopModule="t"};
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"pair.sv")],options);
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "call");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach (var (kind,name,link) in new[]{(UhdmObjectType.FuncCall,"pair","Function"),(UhdmObjectType.TaskCall,"write_pair","Task")})
    {
        var call=graph.GetFactory(kind).Single(n=>n.Name==name);
        AssertEq(call.GetFieldRef(link)!.Name,name);
        AssertEq(call.GetFieldList("Tf_call_args").Count,2);
    }
    foreach (var arguments in new[]{"","4","4,7,2","4,",",7","4,,7",".a(4),.a(7)",".unknown(4),.b(7)",".a(4),7"})
    {
        var bad=source.Replace("pair(4,7)","pair("+arguments+")");
        var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"arity.sv")],options);
        AssertTrue(!check.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_INTERFACE_CALL"),"accepted "+arguments);
    }
});

RunTest("interface_slice_preserves_actual_storage_and_parameter_width", () =>
{
    const string source="""
        interface Bus #(parameter W=1); logic [W-1:0] v; endinterface
        module peer(interface p[1:2]); endmodule
        module t;
          Bus #(.W(7)) bus[5:2]();
          int runtime_index;
          peer child(bus[3+:2]);
        endmodule
        """;
    var options=new ElaborationOptions {TopModule="t"};
    foreach (var select in new[]{"3+:2","4-:2","4:3"})
    {
        var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("3+:2",select),"slice.sv")],options);
        AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "slice");
        var graph=UhdmDatabase.Load(db!.ToPackedBytes());
        var ports=graph.GetFactory(UhdmObjectType.Port).ToDictionary(p=>p.Name);
        AssertEq(ports.Count,2);
        for (int i=1;i<=2;i++)
        {
            var port=ports[$"p[{i}].v"];
            AssertEq(port.GetFieldRef("High_conn")!.GetFieldString("VpiFullName"),$"bus[{5-i}].v");
            AssertEq(port.GetFieldRef("Low_conn")!.GetFieldRef("Actual_group")!.GetFieldInt("VpiSize"),7L);
        }
    }
    {
        var revResult=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("3+:2","3:4"),"rev_slice.sv")],options);
        AssertTrue(revResult.TryGetValue(out var revDb,out var revWhy),revWhy?.Message ?? "3:4");
        var revPorts=UhdmDatabase.Load(revDb!.ToPackedBytes()).GetFactory(UhdmObjectType.Port).ToDictionary(p=>p.Name);
        AssertEq(revPorts.Count,2);
        for (int i=1;i<=2;i++)
            AssertEq(revPorts[$"p[{i}].v"].GetFieldRef("High_conn")!.GetFieldString("VpiFullName"),$"bus[{2+i}].v");
    }
    foreach (var select in new[]{"5+:2","2-:2","4:2","3+:0","runtime_index+:2","3+:runtime_index","3+:2147483647"})
    {
        var bad=source.Replace("3+:2",select);
        var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"bad_slice.sv")],options);
        AssertTrue(!check.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_INTERFACE_SHAPE") &&
            error.Message.Contains("bad_slice.sv:6"),"accepted or misreported "+select);
    }
});

RunTest("constant_frame_cannot_swallow_effects", () =>
{
    foreach (string action in new[]{"hits++","--hits","hits=3","hits+=3","$display(1)","record()","local_count++"})
    {
        string source="module t; int hits; int result; function void record(); hits=1; endfunction "+
            "function automatic int read_value(); int local_count=0; "+action+"; return 73; endfunction "+
            "initial result=read_value(); endmodule";
        var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
        AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? action);
        var graph=UhdmDatabase.Load(db!.ToPackedBytes());
        var runtime=graph.GetFactory(UhdmObjectType.FuncCall).Any(call=>call.Name=="read_value");
        AssertTrue(runtime==(action!="local_count++"),"incorrect fold decision for "+action);
    }
});

RunTest("queue_singleton_pattern_retains_shape", () =>
{
    const string source="module t; typedef string names_t[$]; names_t names; initial begin names='{\"a\"}; names[0:0]='{\"b\"}; end endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "queue pattern");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var patterns=graph.GetFactory(UhdmObjectType.Operation)
        .Where(op=>op.GetFieldInt("VpiOpType")==UhdmVpi.VpiAssignmentPatternOp).ToArray();
    AssertEq(patterns.Length,2);
    foreach (var item in patterns) AssertEq(item.GetFieldList("Operands").Count,1);
});

RunTest("interface_typedef_formal_uses_selected_actual", () =>
{
    const string source="interface bus #(parameter int W=3)(); typedef logic [W-1:0] addr_t; endinterface module child(bus p[2]); localparam type T=p[1].addr_t; T v; logic [p[0].W:0] w; endmodule module t; bus #(12) a[5:3](); child u(a[4:3]); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"slice.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "slice");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var vars=graph.GetFactory(UhdmObjectType.LogicVar);
    AssertTrue(vars.Single(v=>v.Name=="v").GetFieldInt("VpiSize")==12,"formal element alias");
    AssertTrue(vars.Single(v=>v.Name=="w").GetFieldInt("VpiSize")==13,"formal element parameter");
});

RunTest("unsigned_typedef_default_and_explicit_map_key", () =>
{
    foreach (var word in new[]{"int","integer"})
    {
        string src=$"typedef {word} unsigned Key; class Map #(type K=Key); int entries[K]; endclass "+
            $"class Child extends Map#({word} unsigned); endclass "+
            $"module t; Map a; Map#({word} unsigned) b; Map#({word}) c; Map#(Key) d; endmodule";
        var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
        AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "unsigned key");
        var graph=UhdmDatabase.Load(db!.ToPackedBytes());
        var classes=graph.GetFactory(UhdmObjectType.ClassDefn).ToDictionary(c=>c.Name);
        AssertEq(classes.Count,3);
        var parent=classes["Child"].GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!
            .GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn");
        AssertTrue(parent==classes["Map"],"unsigned base detached");
        foreach (var name in new[]{"Map","Map#("+word+")"})
        {
            var cls=classes[name];
            var map=cls.GetFieldList("Variables").Single().GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
            var key=map.GetFieldRef("Index_typespec")!.GetFieldRef("Actual_typespec")!;
            AssertEq(key.GetFieldBool("VpiSigned"),name!="Map");
            AssertEq(key.ObjectType,word=="int" ? UhdmObjectType.IntTypespec : UhdmObjectType.IntegerTypespec);
            AssertTrue(key==cls.GetFieldList("Parameters").Single().GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec"),name);
        }
    }
});

RunTest("static_result_identity", () =>
{
    const string src="module t; function static int ctr(); ctr=ctr+1; endfunction "+
        "function automatic int fresh(); fresh=fresh+1; endfunction "+
        "int a,b; initial begin a=ctr(); b=ctr(); end endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "result");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var counter=graph.GetFactory(UhdmObjectType.Function).Single(f=>f.Name=="ctr");
    var calls=graph.GetFactory(UhdmObjectType.FuncCall).Where(c=>c.Name=="ctr").ToArray();
    AssertTrue(calls.Length==2 && calls.All(c=>c.GetFieldRef("Function")==counter),"two live calls");
    foreach(var f in graph.GetFactory(UhdmObjectType.Function))
        AssertTrue(f.GetFieldRef("Return")!.GetFieldList("Attributes").Any(a=>a.Name=="vfe.static_result.1")==
            (f==counter),"qualified storage");
});

RunTest("module_local_lifetime", () =>
{
    const string src="module automatic t; function int next_id(); static int serial=0; return ++serial; endfunction "+
        "function automatic void check(); for(int i=0;i<2;i++) begin int dst=next_id(); end endfunction endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "lifetime");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var vars=graph.GetFactory(UhdmObjectType.IntVar);
    var dst=vars.Single(v=>v.Name=="dst");
    var counter=vars.Single(v=>v.Name=="serial");
    AssertTrue(dst.GetFieldBool("VpiAutomatic") && dst.GetFieldRef("Expr")?.ObjectType==UhdmObjectType.FuncCall,"runtime call");
    AssertTrue(!counter.GetFieldBool("VpiAutomatic") && counter.Parent!.GetFieldBool("VpiAutomatic") &&
        counter.GetFieldList("Attributes").Any(a=>a.Name=="vfe.static_local.1"),"counter lifetime");
});

RunTest("array_result_activation", () =>
{
    const string src="module t; typedef int R[8]; function automatic R gen(); R x; return x; endfunction "+
        "function automatic void f(); begin R dst=gen(); end endfunction endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "result");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var map=graph.GetFactory(UhdmObjectType.ArrayVar).Single(a=>a.Name=="dst");
    AssertTrue(map.GetFieldBool("VpiAutomatic") && map.GetFieldRef("Expr")?.ObjectType==UhdmObjectType.FuncCall,"activation");
    foreach(string bad in new[]{"int dst[7]","int dst[$]","string dst[8]","int dst[7:0]"})
        AssertTrue(!compile(src.Replace("R dst",bad)).TryGetValue(out _,out var err) &&
            err!.Message.Contains("VFE_ARRAY_RETURN"),bad);
});

RunTest("map_result_domain", () =>
{
    const string src="module t; typedef string M[int]; function automatic M make(); M x; return x; endfunction "+
        "function automatic void f(); begin string dst[int]=make(); end endfunction endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "result");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var map=graph.GetFactory(UhdmObjectType.ArrayVar).Single(a=>a.Name=="dst");
    var result=map.GetFieldRef("Expr")!.GetFieldRef("Function")!.GetFieldRef("Return")!;
    AssertTrue(result.ObjectType==UhdmObjectType.StringVar &&
        result.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.Name=="assoc_int","map ABI");
    foreach(string bad in new[]{"string dst[string]","string dst[*]","int dst[int]","string dst[byte]"})
        AssertTrue(!compile(src.Replace("string dst[int]",bad)).TryGetValue(out _,out var err) &&
            err!.Message.Contains("VFE_MAP_RESULT_TYPE"),bad);
});

RunTest("record_iterator_offsets", () =>
{
    const string src="module t; typedef struct packed {int x,y;} Pair; typedef struct packed {Pair p; int z;} Entry; "+
        "Entry a[$],b[$]; initial b=a.find_first with (item.p.x==1); endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "offset");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var slice=graph.GetFactory(UhdmObjectType.PartSelect).Single();
    AssertTrue(slice.GetFieldRef("Left_range")!.GetFieldString("VpiValue").EndsWith(":95") &&
        slice.GetFieldRef("Right_range")!.GetFieldString("VpiValue").EndsWith(":64"),"absolute slice");
    foreach(string bad in new[]{"p.missing","z.x","p.x.y","missing.x"})
        AssertTrue(!compile(src.Replace("p.x",bad)).TryGetValue(out _,out var err) &&
            err!.Message.Contains("VFE_UNSUPPORTED_ARRAY_METHOD"),bad);
});

RunTest("class_unique_member_identity", () =>
{
    const string src="class C; int code; string label; endclass module t; C q[$]; int k[$]; "+
        "initial k=q.unique_index(row) with (row.code%3); endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "member");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var owner=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single(c=>c.Name=="unique_index");
    var path=owner.GetFieldRef("With")!.GetFieldList("Operands").First().GetFieldList("Path_elems");
    AssertTrue(path.Count==2 && path[0].GetFieldRef("Actual_group")!.Parent==owner &&
        path[1].GetFieldRef("Actual_group")?.Parent?.Name=="C","receiver and field");
    foreach(string legal in new[]{"row.label","row"})
        AssertTrue(compile(src.Replace("(row.code%3)","("+legal+")")).TryGetValue(out _,out var whyLegal),whyLegal?.Message ?? legal);
    foreach(string bad in new[]{"row.missing","row.code++"})
        AssertTrue(!compile(src.Replace("row.code",bad)).TryGetValue(out _,out var err) &&
            err!.Message.Contains("VFE_UNSUPPORTED_ARRAY_METHOD"),bad);
});

RunTest("text_projection_domains_and_iterator_bits", () =>
{
    const string src="module t; string words[$],keys[$]; int q[$],idx[$],n; initial begin "+
        "keys=words.unique(s) with (s.toupper); n=words.sum with (item.len()); "+
        "idx=q.find_index(i) with (i[2]==1); end endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "text");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var bits=graph.GetFactory(UhdmObjectType.BitSelect).Single();
    AssertTrue(bits.GetFieldRef("Actual_group")?.Parent?.Name=="find_index","bit owner");
    AssertTrue(compile(src.Replace("s.toupper","s.len()")).TryGetValue(out _,out var whyLength),whyLength?.Message ?? "integral key");
    foreach(var invalid in new[]{src.Replace("item.len()","item.tolower"),src.Replace("item.len()","item.len(1)")})
        AssertTrue(!compile(invalid).TryGetValue(out _,out var whyBad) &&
            whyBad!.Message.Contains("VFE_UNSUPPORTED_ARRAY_METHOD"),invalid);
});

RunTest("text_sequence_declaration_ownership", () =>
{
    const string src="module t; string a[]='{\"left\",\"right\"}; function int f(string text); "+
        "static string q[$]='{\"abc\",\"\"}; return text inside {q}; endfunction endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "text");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach(string name in new[]{"a","q"})
    {
        var array=graph.GetFactory(UhdmObjectType.ArrayVar).Single(a=>a.Name==name);
        var init=array.GetFieldRef("Expr")!;
        AssertTrue(init.Parent==array && init.GetFieldList("Operands").Count==2,"text pattern "+name);
    }
});

RunTest("function_membership_preserves_return_width_and_count", () =>
{
    const string src="module t; int n; function bit [7:0] sample_value(); n++; return 25; endfunction "+
        "initial if (sample_value() inside {3,[10:50],99}) $display(n); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "call set");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var call=graph.GetFactory(UhdmObjectType.FuncCall).Single(f=>f.Name=="sample_value");
    var operands=call.Parent!.GetFieldList("Operands");
    AssertTrue(operands.Count==4 && operands[0]==call && operands[2].ObjectType==UhdmObjectType.Range &&
        call.GetFieldRef("Function")?.GetFieldInt("VpiSize")==8,"no duplication or narrowing");
});

RunTest("handle_locator_preserves_single_membership_subject", () =>
{
    const string src="class C; int calls; function int read(); calls++; return calls; endfunction endclass "+
        "module t; C x, a[3], hits[$]; initial begin if (x.read() inside {[-3:1],9}) $display(1); "+
        "hits=a.find(x) with (x.read() inside {1,3}); end endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "handle");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var calls=graph.GetFactory(UhdmObjectType.MethodFuncCall).Where(c=>c.Name=="read").ToArray();
    AssertTrue(calls.Length==2 && calls.All(c=>c.Parent!.GetFieldList("Operands").First()==c),"exactly one call per subject");
    var find=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single(c=>c.Name=="find");
    var member=find.GetFieldRef("With")!.GetFieldList("Operands").First();
    AssertTrue(member.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")!.Parent==find,"iterator shadow");
    AssertTrue(!compile(src.Replace("x.read() inside {1,3}","x.read(4) inside {1,3}")).TryGetValue(out _,out var err)
        && err!.Message.Contains("VFE_INVALID_CALL_ARGUMENT"),"too many arguments");
});

RunTest("projected_reductions_keep_cast_and_shape", () =>
{
    const string src="module t; int n; int item; byte q[$]; bit [7:0] m[2][3]; initial begin "+
        "n=m.sum with (item.sum with (item)); n=q.sum with (int'(item)); q.find with (item>1); end endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "fold");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var sums=graph.GetFactory(UhdmObjectType.MethodFuncCall).Where(c=>c.Name=="sum").ToArray();
    AssertTrue(sums.Length==2 && graph.GetFactory(UhdmObjectType.MethodTaskCall).Single().Name=="find","call kinds");
    var typed=sums.Single(s=>s.GetFieldRef("Prefix")!.Name=="q");
    var cast=typed.GetFieldRef("With")!;
    AssertTrue(cast.GetFieldInt("VpiSize")==32 &&
        cast.GetFieldList("Operands").Single().GetFieldRef("Actual_group")?.Parent==typed,"cast binding");
    foreach(string bad in new[]{"item.xor with (item)","item.sum with (item+1)","item","item.sum with (n)"})
        AssertTrue(!compile(src.Replace("item.sum with (item)",bad)).TryGetValue(out _,out var err) &&
            err!.Message.Contains("VFE_UNSUPPORTED_ARRAY_METHOD"),bad);
});

RunTest("query_initializer_lifetime_and_predicate", () =>
{
    const string src="module t; function bit even(int x); return x%2==0; endfunction "+
        "function automatic int pick(); int q[]={1,2}; static int keep[$]={4}; "+
        "int k[$]=q.find_first_index(i) with (even(i)); return k[0]; endfunction endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "predicate");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var locals=graph.GetFactory(UhdmObjectType.Function).Single(f=>f.Name=="pick").GetFieldList("Variables");
    AssertTrue(locals.Count==3 && locals.All(v=>v.GetFieldRef("Expr")!=null &&
        v.GetFieldBool("VpiAutomatic")==(v.Name!="keep")),"sequence lifetimes");
    var method=locals.Single(v=>v.Name=="k").GetFieldRef("Expr")!;
    var predicate=method.GetFieldRef("With")!;
    AssertTrue(predicate.GetFieldRef("Function")?.Name=="even" &&
        predicate.GetFieldList("Tf_call_args").Single().GetFieldRef("Actual_group")?.Parent==method,"iterator identity");
    // The formal belongs to the function, and a sum of single bits is a value.
    foreach(var legal in new[]{src.Replace("return x%2","return x++%2"),src.Replace("k[$]=q.find_first_index","k[$]; k[0]=q.sum")})
        AssertTrue(compile(legal).TryGetValue(out _,out var whyLegal),whyLegal?.Message ?? legal);
    foreach(var bad in new[]{src.Replace("even(i)","even(i,i)"),src.Replace("even(int x)","even(ref int x)"),
        src.Replace("find_first_index","sum")})
        AssertTrue(!compile(bad).TryGetValue(out _,out var err) &&
            (err!.Message.Contains("VFE_UNSUPPORTED_ARRAY") || err.Message.Contains("VFE_INVALID_CALL_ARGUMENT")),bad);
});

RunTest("text_locators_preserve_key_and_value_domains", () =>
{
    const string src="module t; string q[$],outq[$]; int m[string],a[],x; initial begin "+
        "outq=q.find(x) with (x==\"blue\"); outq=m.find_index(x) with (x>4); "+
        "a.sort(x) with (x>=0?x:-x); end endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "text locator");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach(var method in new[]{"find","find_index"})
    {
        var call=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single(c=>c.Name==method);
        var iter=call.GetFieldRef("With")!.GetFieldList("Operands")[0].GetFieldRef("Actual_group")!;
        AssertTrue(iter.Parent==call && iter.ObjectType==(method=="find"?UhdmObjectType.StringVar:UhdmObjectType.IntVar),method);
    }
    foreach(string bad in new[]{"a.sort(x) with (x?x++:0)","m.find_index(x) with (x.index>0)","q.find(x) with (x+1)"})
    {
        var text=bad.StartsWith("a.",StringComparison.Ordinal) ? bad : "outq="+bad;
        AssertTrue(!compile(src.Replace("a.sort(x) with (x>=0?x:-x)",text)).TryGetValue(out _,out var err)
            && err!.Message.Contains("VFE_UNSUPPORTED_ARRAY_METHOD"),bad);
    }
});

RunTest("enum_bits_keep_high_limbs_and_carry", () =>
{
    const string src="module t; typedef enum logic [95:0] {A=96'h1ffffffffffffffff,B} E; "+
        "initial $display(B[95:64],A[0]); endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "wide labels");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var label=graph.GetFactory(UhdmObjectType.EnumConst).Single(c=>c.Name=="B");
    AssertTrue(label.GetFieldString("VpiValue").EndsWith("20000000000000000",StringComparison.Ordinal),"carry");
    AssertEq(graph.GetFactory(UhdmObjectType.BitSelect).Count,0);
    AssertTrue(!compile(src.Replace("96'h1ffffffffffffffff","undefined_label")).TryGetValue(out _,out var error)
        && error!.Message.Contains("VFE_UNRESOLVED_ENUM_VALUE"),"undefined label");
});

RunTest("enum_map_choice_preserves_nominal_type", () =>
{
    const string src="module t; typedef enum logic [1:0] {A=0,B=2} E; typedef enum logic [1:0] {X=0,Y=2} F; "+
        "E m[int]; F f; bit b; initial $display(b?m[0]:B,b?E'(3):A,b?B:f,b?A:2'd2); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "enum choices");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var choices=graph.GetFactory(UhdmObjectType.Operation).Where(x=>x.GetFieldInt("VpiOpType")==UhdmVpi.VpiConditionOp).ToArray();
    AssertEq(choices.Length,4);
    var type=graph.GetFactory(UhdmObjectType.BitSelect).Single().GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
    AssertTrue(type?.ObjectType==UhdmObjectType.EnumTypespec,"selected enum");
    for(int k=0;k<4;k++)
        AssertTrue(ReferenceEquals(choices[k].GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec"),k<2 ? type : null),"domain "+k);
});

RunTest("sparse_navigation_requires_writable_cursor", () =>
{
    const string src="typedef struct { int d[int unsigned]; } R; module t; R a[int unsigned]; int unsigned i; "+
        "initial $display(a.first(i),a.last(i),a[i].d.next(i),a[i].d.prev(i)); endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "navigation");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach(var name in new[]{"owners.first","owners.last","cells.next","cells.prev"})
    {
        var call=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single(c=>c.Name=="vfe.sparse.1."+name);
        AssertEq(call.GetFieldList("Tf_call_args").Last().GetFieldRef("Actual_group")?.Name,"i");
    }
    foreach(string invalid in new[]{"a.first()","a.first(1)","a.next(i+1)","a[i++].d.prev(i)","a[i].d.last(i,i)"})
        AssertTrue(!compile(src.Replace("a.first(i)",invalid)).TryGetValue(out _,out var err)
            && err!.Message.Contains("VFE_UNSUPPORTED_RECORD_MAP"),invalid);
    foreach(string decl in new[]{"int i;","const int unsigned i=1;","byte unsigned i;"})
        AssertTrue(!compile(src.Replace("int unsigned i;",decl)).TryGetValue(out _,out var err)
            && err!.Message.Contains("VFE_UNSUPPORTED_RECORD_MAP"),decl);
});

RunTest("sparse_query_preserves_owner_and_cell_domains", () =>
{
    const string src="typedef struct { int d[int unsigned]; } R; module t; R a[int unsigned]; int i; "+
        "initial $display(a.num(),a.exists(i),a[i].d.size(),a[i].d.exists(9)); endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "sparse queries");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(graph.GetFactory(UhdmObjectType.Attribute).Single(a=>a.Name=="vfe.sparse_rows.1").GetFieldString("VpiValue"),"32,32");
    var calls=graph.GetFactory(UhdmObjectType.MethodFuncCall);
    foreach(var (name,arity) in new[]{("owners.count",0),("owners.exists",1),("cells.count",1),("cells.exists",2)})
        AssertEq(calls.Single(c=>c.Name=="vfe.sparse.1."+name).GetFieldList("Tf_call_args").Count,arity);
    foreach(string invalid in new[]{"a[i++].d.size()","a[i].d.num(7)","a.exists()","a[i].d.exists(1,2)","a[i].d.exists(32'hx)"})
        AssertTrue(!compile(src.Replace("a[i].d.exists(9)",invalid)).TryGetValue(out _,out var err)
            && err!.Message.Contains("VFE_UNSUPPORTED_RECORD_MAP"),invalid);
});

RunTest("text_parameter_formatting_keeps_dynamic_identity", () =>
{
    const string src="module t; parameter string dyn=\"\"; parameter raw=\"\"; initial $display(\"%s%s\",dyn,raw); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "typed text");
    var constants=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constant)
        .Where(c=>c.GetFieldString("VpiValue")=="STRING:").ToArray();
    AssertEq(constants.Length,2);
    AssertEq(constants.Count(c=>c.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.ObjectType
        ==UhdmObjectType.StringTypespec),1);
});

RunTest("quoted_parameter_width_depends_on_destination", () =>
{
    const string src="module t; localparam string s=\"\\000a\\000b\"; localparam bit [11:0] p=\"AZ\"; "+
        "localparam string z=\"\"; localparam i=\"\"; "+
        "initial $display($bits(s),$bits(p),$bits(z),$bits(i),p); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "width");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var values=graph.GetFactory(UhdmObjectType.Constant).Select(c=>c.GetFieldString("VpiDecompile")).ToArray();
    foreach(string expected in new[]{"16","12","0","8"})
        AssertTrue(values.Contains(expected),string.Join(",",values));
});

RunTest("byte_array_literal_uses_declaration_order", () =>
{
    const string src="module t; byte a[5:2]=\"AZ\"; initial a=\"\\377\\000ABCD\"; endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "bytes");
    var patterns=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Operation)
        .Where(o=>o.GetFieldInt("VpiOpType")==UhdmVpi.VpiAssignmentPatternOp)
        .Select(o=>string.Join(",",o.GetFieldList("Operands").Select(c=>c.GetFieldString("VpiDecompile")))).ToArray();
    AssertTrue(patterns.Length==2 && patterns.Contains("65,90,0,0") && patterns.Contains("255,0,65,66"),string.Join("/",patterns));
    foreach (string invalid in new[]{"[3][2]","[65537]"})
        AssertTrue(!compile(src.Replace("[5:2]",invalid)).TryGetValue(out _,out var error)
            && error!.Message.Contains("VFE_UNSUPPORTED_BYTE_LITERAL"),invalid);
});

RunTest("sparse_seek_checks_zero_then_successor", () =>
{
    const string src="typedef struct { int d[int unsigned]; } R; module t; R a[int unsigned]; int s; "+
        "initial begin a[1].d[2]=9; foreach(a[s].d[j]) s+=a[1].d[j]; end endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "seek");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var calls=graph.GetFactory(UhdmObjectType.MethodFuncCall);
    AssertEq(calls.Count(c=>c.Name=="exists"),1);
    AssertEq(calls.Count(c=>c.Name=="next"),2);
    AssertEq(calls.Count(c=>c.Name=="first"),0);
    foreach (string invalid in new[]{"s++","32'hx","s:0"})
        AssertTrue(!compile(src.Replace("a[s]","a["+invalid+"]")).TryGetValue(out _,out var error)
            && error!.Message.Contains("VFE_UNSUPPORTED_RECORD_MAP"),invalid);
});

RunTest("constant_string_result_is_published_only_on_success", () =>
{
    const string src="module t; function automatic string f(input int n); string p=\"data\"; "+
        "f=$sformatf(\"%s%%\",p); for(int i=-1;i<n;++i) f=$sformatf(\"%s[%0d]\",f,i); endfunction "+
        "localparam string a=f(2); localparam b=$sformatf(\"%0d\",32'hffffffff); initial $display(a,b); endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "formatted");
    var values=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constant)
        .Select(c=>c.GetFieldString("VpiValue")).ToHashSet();
    AssertTrue(values.Contains("STRING:data%[-1][0][1]") && values.Contains("STRING:4294967295"),"formatted string lost");
    foreach(string bad in new[]{"%s[%q]","%s%","%s","%s%0d%0d"})
        AssertTrue(!compile(src.Replace("%s[%0d]",bad)).TryGetValue(out _,out var err)
            && err!.Message.Contains("VFE_CONST_STRING"),bad);
});

RunTest("sparse_record_binds_nested_cursor", () =>
{
    const string src="typedef struct { int d[int unsigned]; } R; module t; R a[int unsigned]; int s; "+
        "initial begin a[1].d[2]=9; foreach(a[i]) foreach(a[i].d[j]) s+=a[i].d[j]; end endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "sparse");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(graph.GetFactory(UhdmObjectType.MethodFuncCall).Count(c=>c.Name=="first"),1);
    AssertEq(graph.GetFactory(UhdmObjectType.MethodFuncCall).Count(c=>c.Name=="next"),2);
    AssertTrue(!compile(src.Replace("a[i].d[j])","a[s++].d[j])")).TryGetValue(out _,out var err)
        && err!.Message.Contains("VFE_UNSUPPORTED_RECORD_MAP"),"side-effecting owner");
    foreach (string invalid in new[]{"s=a[1];","s=a[1].d;","a[1].d[s++]=1;"})
        AssertTrue(!compile(src.Replace("a[1].d[2]=9;",invalid)).TryGetValue(out _,out var reason)
            && reason!.Message.Contains("VFE_UNSUPPORTED_"),invalid);
});

RunTest("explicit_this_matrix_bypasses_local", () =>
{
    const string src="typedef struct { int d[2][3]; } R; class C; R row; function void f(); int row; "+
        "foreach(this.row.d[i]) foreach(this.row.d[i][j]) this.row.d[i][j]=i+j+row; endfunction endclass "+
        "module t; C c; initial begin c=new; c.f(); end endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "matrix");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(graph.GetFactory(UhdmObjectType.ArrayVar).Count(m=>m.Name=="row.d"),1);
    AssertEq(graph.GetFactory(UhdmObjectType.ForStmt).Count(),2);
    AssertTrue(!graph.GetFactory(UhdmObjectType.MethodFuncCall).Any(c=>c.Name=="size"),"size on flattened matrix");
    AssertTrue(!compile(src.Replace("d[i][j])","d[i++][j])")).TryGetValue(out _,out var err)
        && err!.Message.Contains("VFE_UNSUPPORTED_FOREACH"),"side-effecting row");
});

RunTest("constant_foreach_nested_record_order", () =>
{
    const string src="module t; typedef struct packed { bit [1:0][7:0] f; } S; "+
        "function automatic int fold(); S a[1]; a='{'{'{3,7}}}; fold=0; "+
        "foreach(a[i]) foreach(a[i].f[j]) fold=10*fold+a[i].f[j]; endfunction localparam int p=fold(); endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "record");
    var pa=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ParamAssign).Single();
    AssertEq(pa.GetFieldRef("Rhs")!.GetFieldString("VpiDecompile"),"37");
    foreach (string bad in new[]{src.Replace("3,7","3"),src.Replace("3,7","3,7,8")})
        AssertTrue(!compile(bad).TryGetValue(out _,out var err) && err!.Message.Contains("VFE_CONST_FOREACH"),bad);
});

RunTest("constant_foreach_reports_elaboration_displays_once", () =>
{
    const string src="module t; function automatic int f(); string s=\"a\"; f=0; s=\"abc\"; "+
        "foreach(s[i]) begin $display(i); f+=i; end endfunction localparam int a=f(); endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "display");
    AssertEq(string.Join(",",db!.ConstantDisplays),"0,1,2");
    var packed=UhdmDatabase.Load(db.ToPackedBytes());
    AssertEq(packed.ConstantDisplays.Count,0);
    AssertEq(packed.GetFactory(UhdmObjectType.ParamAssign).Single().GetFieldRef("Rhs")!.GetFieldString("VpiDecompile"),"3");
    AssertTrue(!compile(src.Replace("$display(i)","$display(i,i)")).TryGetValue(out _,out var err)
        && err!.Message.Contains("VFE_CONST_FOREACH"),"unsupported display");
});

RunTest("constant_foreach_folds_bounds_and_restores_shadow", () =>
{
    const string src="module t; function automatic int f(); int i; int a[4:2][1:2]; i=15; f=0; "+
        "foreach(a[i,j]) begin if(i==3) break; if(j==1) continue; f+=i+j; end f+=i; endfunction "+
        "localparam int p=f(); endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "fold");
    var pa=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ParamAssign).Single();
    AssertEq(pa.GetFieldRef("Rhs")!.GetFieldString("VpiDecompile"),"21");
    foreach (string bad in new[]{src.Replace("a[i,j]","a[i,j,k]"),src.Replace("a[i,j]","a[i,i]")})
        AssertTrue(!compile(bad).TryGetValue(out _,out var err) && err!.Message.Contains("VFE_CONST_FOREACH"),bad);
});

RunTest("foreach_break_targets_entire_loop", () =>
{
    const string src="module t; int a[2][3]; string s; initial begin foreach(a[i,j]) begin "+
        "repeat(2) break; if(i==j) break; continue; end foreach(s[k]) if(k==2) break; end endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    foreach (bool exits in new[]{false,true})
    {
        AssertTrue(compile(exits ? src : src.Replace("if(i==j) break;","")).TryGetValue(out var db,out var why),why?.Message ?? "break");
        var graph=UhdmDatabase.Load(db!.ToPackedBytes());
        AssertEq(graph.GetFactory(UhdmObjectType.BreakStmt).Count(),exits ? 4 : 2);
        AssertEq(graph.GetFactory(UhdmObjectType.ForStmt).Count(l=>l.GetFieldList("VpiForInitStmts").Count()==2),exits ? 1 : 0);
        AssertEq(graph.GetFactory(UhdmObjectType.MethodFuncCall).Count(c=>c.Name=="len"),1);
    }
});

RunTest("foreach_nested_record_preserves_member_axes", () =>
{
    const string src="typedef struct packed { bit [3:4][9:8] field; } S; typedef struct packed { S data; } R; "+
        "module t; R rows[3]; int x; initial foreach(rows[0].data.field[i,j]) x=i+j; endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "member");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var loops=graph.GetFactory(UhdmObjectType.ForStmt).ToArray();
    AssertEq(loops.Length,2);
    string Start(UhdmNode loop)=>loop.GetFieldRef("VpiForInitStmt")!.GetFieldRef("Rhs")!.GetFieldString("VpiDecompile");
    AssertEq(Start(loops[0]),"3");
    AssertEq(Start(loops[0].GetFieldRef("VpiStmt")!),"9");
    AssertTrue(!graph.GetFactory(UhdmObjectType.MethodFuncCall).Any(c=>c.Name=="size"),"runtime size");
    foreach (var bad in new[]{src.Replace("[i,j]","[i,j,k]"),src.Replace("rows[0]","rows[x++]"),src.Replace("rows[0]","rows[missing]")})
        AssertTrue(!compile(bad).TryGetValue(out _,out var err) && err!.Message.Contains("VFE_UNSUPPORTED_FOREACH"),bad);
});

RunTest("foreach_skips_positions_without_flattening_packed_axes", () =>
{
    const string src="module t; bit [2:1][4:3] a[5:6][8:7]; int n; initial foreach(a[,j,,m]) n=j+m; endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "foreach");
    var loops=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ForStmt).ToArray();
    AssertEq(loops.Length,2);
    string Start(UhdmNode loop)=>loop.GetFieldRef("VpiForInitStmt")!.GetFieldRef("Rhs")!.GetFieldString("VpiDecompile");
    AssertEq(Start(loops[0]),"8");
    AssertEq(Start(loops[0].GetFieldRef("VpiStmt")!),"4");
    foreach (var omitted in new[]{"",",,,"})
    {
        var skipped=compile(src.Replace("a[,j,,m]) n=j+m","a["+omitted+"]) n=3"));
        AssertTrue(skipped.TryGetValue(out var empty,out _),"empty axis list");
        var guard=UhdmDatabase.Load(empty!.ToPackedBytes()).GetFactory(UhdmObjectType.IfStmt).Single();
        AssertEq(guard.GetFieldRef("VpiCondition")!.GetFieldString("VpiDecompile"),"0");
        AssertTrue(guard.GetFieldRef("VpiStmt")!=null,"lost inactive body");
    }
    foreach (var invalid in new[]{"i,j,k,m,n","i,i","i,,i","ang,ang",",,,,"})
        AssertTrue(!compile(src.Replace(",j,,m",invalid)).TryGetValue(out _,out var error) &&
            error!.Message.Contains("VFE_UNSUPPORTED_FOREACH"),invalid);
});

RunTest("external_constructor_defaults_come_from_prototype", () =>
{
    const string src="class Box #(type T=real); typedef int unsigned size_t; T value; "+
        "extern function new(string s=\"abc\",size_t n=41); endclass "+
        "function Box::new(string s,Box::size_t n); endfunction module t; Box a; Box#(real) b; Box#(int) c; endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "constructor");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var owners=graph.GetFactory(UhdmObjectType.ClassDefn).ToDictionary(c=>c.Name);
    AssertEq(owners.Count,2);
    AssertEq(owners["Box"].GetFieldList("Variables").Single().ObjectType,UhdmObjectType.RealVar);
    AssertEq(owners["Box#(int)"].GetFieldList("Variables").Single().ObjectType,UhdmObjectType.IntVar);
    foreach (var cls in owners.Values)
    {
        var ports=cls.GetFieldList("Task_funcs").Single().GetFieldList("Io_decls");
        AssertTrue(ports[0].GetFieldRef("Expr")!=null,"missing string default");
        AssertEq(ports[1].GetFieldRef("Expr")!.GetFieldString("VpiDecompile"),"41");
        AssertTrue(!ports[1].GetFieldBool("VpiSigned"),"qualified type lost");
    }
    foreach (var bad in new[]{src.Replace("Box::size_t n)","Box::size_t n=42)"),
        src.Replace("string s,","string s=\"ABC\","),src.Replace("Box::size_t","Other::size_t")})
        AssertTrue(!compile(bad).TryGetValue(out _,out var error) && error!.Message.Contains("VFE_INVALID_EXTERNAL_METHOD"),bad);
});

RunTest("typed_allocation_selects_derived_constructor", () =>
{
    const string src="class A; function new(int x); endfunction endclass class B extends A(7); "+
        "function new(int y); endfunction endclass module t; A a; initial a=B::new(13); endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "typed constructor");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var owner=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="B");
    var call=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single();
    AssertTrue(owner==call.GetFieldRef("Prefix")!.GetFieldRef("Actual_group"),"upcast lost selected type");
    AssertEq(owner.GetFieldRef("Extends")!.GetFieldList("Arguments").Single().GetFieldString("VpiDecompile"),"7");
    AssertEq(call.GetFieldList("Tf_call_args").Single().GetFieldString("VpiDecompile"),"13");
    AssertTrue(compile(src.Replace("A(7)","A(.x(7))")).TryGetValue(out var named,out var unnamed),unnamed?.Message ?? "base argument by name");
    AssertEq(UhdmDatabase.Load(named!.ToPackedBytes()).GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="B")
        .GetFieldRef("Extends")!.GetFieldList("Arguments").Single().GetFieldString("VpiDecompile"),"7");
    foreach (var (bad,code) in new[]{(src.Replace("B::new","Missing::new"),"VFE_UNSUPPORTED_CLASS_NEW"),
        (src.Replace("A(7)","A(.y(7))"),"VFE_INVALID_CALL_ARGUMENT")})
        AssertTrue(!compile(bad).TryGetValue(out _,out var error) && error!.Message.Contains(code),bad);
});

RunTest("package_external_is_owned_and_checked", () =>
{
    const string src="package lib; class Base; int value; endclass endpackage "+
        "package p; class Child extends lib::Base; extern task set(input int x); endclass "+
        "task Child::set(input int x); value=x; endtask endpackage module t; p::Child c; endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text,"owner.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "external");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var child=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="p::Child");
    var task=child.GetFieldList("Task_funcs").Single();
    AssertEq(task.Name,"set");
    AssertTrue(task.Parent==child,"lost receiver");
    AssertEq(graph.GetFactory(UhdmObjectType.Package).Single(p=>p.Name=="p").GetFieldList("Task_funcs").Count,0);
    foreach (var (bad,code) in new[]{
        (src.Replace("Child::set(input int","Child::set(input byte"),"VFE_INVALID_EXTERNAL_METHOD"),
        (src.Replace("endtask","endtask task Child::set(input int x); endtask"),"VFE_DUPLICATE_EXTERNAL_MEMBER"),
        (src.Replace("endtask","endtask task Other::set(); endtask"),"VFE_UNBOUND_EXTERNAL_MEMBER"),
        (src.Replace("lib::Base","lib::Unknown"),"VFE_UNSUPPORTED_CLASS_BASE")})
        AssertTrue(!compile(bad).TryGetValue(out _,out var err) && err!.Message.Contains(code),code);
});

RunTest("unit_imports_follow_source_order_and_visibility", () =>
{
    const string packages="package p; class B; endclass class Wrap #(type T=int); T value; endclass endpackage "+
        "package q; class B; endclass endpackage package r; import p::*; endpackage ";
    const string module="module t; class D extends B; endclass D d; endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(packages+text)],new ElaborationOptions{TopModule="t"});
    foreach (var (imports,expected) in new[]{("import p::B; import q::*;","p::B"),
        ("import p::*; import q::*; import q::B;","q::B"),("import p::*; import p::*;","p::B")})
    {
        var result=compile(imports+module);
        AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? imports);
        var cls=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="t::D");
        var parent=cls.GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!.GetFieldRef("Actual_typespec")!;
        AssertEq(parent.GetFieldRef("Class_defn")!.Name,expected);
    }
    foreach (var bad in new[]{module+" import p::*;","import r::*; "+module,
        "import p::*; import q::*; "+module,"import p::Wrap; module t; Wrap#(p::Missing) w; endmodule"})
        AssertTrue(!compile(bad).TryGetValue(out _,out _),bad);
    var separate=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(packages+"import p::*;","a.sv"),
        SyntaxTree.FromText(module,"b.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(!separate.TryGetValue(out _,out _),"import leaked across source units");
});

RunTest("external_factory_return_preserves_word_sign", () =>
{
    const string src="class Box #(type T=int unsigned); T val; extern static function Box#(T) make(T x); endclass "+
        "function Box#(Box::T) Box::make(T x); Box#(T) b=new; b.val=x; return b; endfunction "+
        "module t; Box a; Box#(int) b; Box#(string) s; endmodule";
    var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text,"factory.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(compile(src).TryGetValue(out var db,out var why),why?.Message ?? "factory");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var owners=graph.GetFactory(UhdmObjectType.ClassDefn).ToDictionary(c=>c.Name);
    foreach (string key in new[]{"Box","Box#(int)","Box#(string)"})
    {
        var cls=owners[key];
        var factory=cls.GetFieldList("Task_funcs").Single();
        AssertTrue(!factory.GetFieldBool("VpiAutomatic"),"lost static qualifier");
        var returned=factory.GetFieldRef("Return")!.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
        AssertTrue(returned.GetFieldRef("Class_defn")==cls,"wrong return owner "+key);
        if (key!="Box#(string)") AssertEq(cls.GetFieldList("Variables").Single().GetFieldBool("VpiSigned"),key!="Box");
    }
    foreach (var bad in new[]{"Other::T","Box::Missing","int","Box::T, T"})
        AssertTrue(!compile(src.Replace("Box::T",bad)).TryGetValue(out _,out var error) &&
            error!.Message.Contains("VFE_INVALID_EXTERNAL_METHOD"),bad);
});

RunTest("external_constructor_binds_each_specialization", () =>
{
    const string decl="class Box #(type T=int); T data; extern function new(T x); extern function T get(); endclass ";
    const string body="function Box::new(Box::T x); data=x; endfunction function Box::T Box::get(); return data; endfunction "+
        "module t; Box a; Box#(bit [8:0]) b; endmodule";
    var compile=(string definition)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(decl,"decl.sv"),
        SyntaxTree.FromText(definition,"impl.sv")],new ElaborationOptions{TopModule="t"});
    var result=compile(body);
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "external");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach(var (name,width) in new[]{("Box",32L),("Box#(bit[8:0])",9L)})
    {
        var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name==name);
        var methods=cls.GetFieldList("Task_funcs").ToDictionary(f=>f.Name);
        AssertEq(methods["new"].GetFieldList("Io_decls").Single().GetFieldInt("VpiSize"),width);
        AssertEq(methods["get"].GetFieldInt("VpiSize"),width);
        AssertTrue(methods["get"].GetFieldRef("Stmt")!=null && methods["new"].GetFieldRef("Stmt")!=null,"empty specialization");
    }
    foreach (string bad in new[]{body.Replace("Box::T x","Other::T x"),body.Replace("Box::T Box","int Box")})
        AssertTrue(!compile(bad).TryGetValue(out _,out var error) && error!.Message.Contains("VFE_INVALID_EXTERNAL_METHOD"),bad);
});

RunTest("external_methods_validate_signatures_and_owners", () =>
{
    const string src="class A; extern task put(int x); class B; extern static function int twice(int x); "+
        "endclass endclass task A::put(int x); endtask function int A::B::twice(int x); return x+x; endfunction module t; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"external.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "extern");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var outer=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="A");
    var inner=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="A::B");
    var task=outer.GetFieldList("Task_funcs").Single();
    var method=inner.GetFieldList("Task_funcs").Single();
    AssertTrue(task.ObjectType==UhdmObjectType.Task && task.GetFieldBool("VpiAutomatic"),"instance task");
    AssertTrue(!method.GetFieldBool("VpiAutomatic") && method.GetFieldRef("Stmt")!=null,"static body");
    AssertEq(method.GetFieldList("Io_decls").Single().GetFieldInt("VpiSize"),32L);
    foreach(var invalid in new[]{src.Replace("function int A::","function bit A::"),
        src.Replace("task A::put(int x)","task A::put(int y)"),
        src.Replace("task A::put(int x)","task A::put(output int x)"),
        src.Replace("task A::put(int x); endtask","function int A::put(int x); endfunction"),
        src.Replace("task A::put(int x)","task A::put(bit [2:0] x)")})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(invalid,"external.sv")],new ElaborationOptions{TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_INVALID_EXTERNAL_METHOD"),invalid);
    }
});

RunTest("qualified_inherited_type_does_not_escape_to_lexical_scope", () =>
{
    const string src="typedef bit [4:0] unrelated; class A; typedef logic [6:0] word_t; endclass "+
        "class B extends A; endclass class C extends B; typedef bit [10:0] word_t; endclass "+
        "module t; class Holder; int id; typedef enum {ON=3} state_t; endclass "+
        "Holder::state_t flag; B::word_t x; C::word_t y; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"inherited.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "type lookup");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var vars=graph.GetFactory(UhdmObjectType.ModuleInst).Single().GetFieldList("Variables");
    AssertEq(vars.Single(v=>v.Name=="x").GetFieldInt("VpiSize"),7L);
    AssertEq(vars.Single(v=>v.Name=="y").GetFieldInt("VpiSize"),11L);
    var holder=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name.EndsWith("::Holder",StringComparison.Ordinal));
    AssertEq(holder.GetFieldList("Variables").Count,1);
    foreach(var bad in new[]{src.Replace("B::word_t","B::unrelated"),
                             src.Replace("B::word_t","B::Missing::word_t"),
                             src.Replace("class B extends A;","class B extends A; int word_t;")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"inherited.sv")],new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_CLASS_TYPE"),bad);
    }
});

RunTest("forward_static_method_keeps_package_identity", () =>
{
    const string src="package P; typedef class Later; class A; "+
        "function int f(); return Later::get(); endfunction endclass "+
        "class Later; static function int get(); return 5; endfunction endclass endpackage "+
        "module t; import P::*; A a; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"forward.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "forward");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var target=graph.GetFactory(UhdmObjectType.Function).Single(f=>f.Name=="get");
    AssertTrue(graph.GetFactory(UhdmObjectType.FuncCall).Single().GetFieldRef("Function")==target,"lost static target");
    var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("static function int get(); return 5; endfunction",
        "static task get(); endtask"),"forward.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_TASK_AS_FUNCTION"),"task returned value");
});

RunTest("constant_array_drives_follow_destination_order", () =>
{
    const string src="typedef logic [7:0] M[5:3]; parameter M P='{17,34,51}; "+
        "module t; logic [7:0] a[2:4]; assign a=P; endmodule";
    var CompileDrive=(string text) =>
        UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text,"drive.sv")],new ElaborationOptions{TopModule="t"});
    var result=CompileDrive(src);
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "drive");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var drivers=graph.GetFactory(UhdmObjectType.ContAssign).ToArray();
    AssertEq(drivers.Length,3);
    for (int i=0;i<drivers.Length;i++)
    {
        var lhs=drivers[i].GetFieldRef("Lhs")!;
        AssertEq(lhs.GetFieldRef("Actual_group")!.Name,"a");
        AssertEq(lhs.GetFieldRef("VpiIndex")!.GetFieldString("VpiValue"),$"UINT:{2+i}");
        AssertEq(drivers[i].GetFieldRef("Rhs")!.GetFieldString("VpiValue"),$"HEX:{11*(i+1)}");
    }
    foreach (var bad in new[]{src.Replace("2:4","2:5"),src.Replace("17,34,51","17,34"),
                              src.Replace("17,34,51","17,34,51,68"),src.Replace("[7:0] a","[6:0] a")})
        AssertTrue(!CompileDrive(bad).TryGetValue(out _,out var error) && error!.Message.Contains("VFE_CONST_ARRAY_") &&
            error.Message.Contains("drive.sv:"),bad);
    var shadow=CompileDrive(src.Replace("module t;","module t; M P;"));
    AssertTrue(shadow.TryGetValue(out var runtime,out _),"runtime shadow");
    AssertEq(runtime!.GetFactory(UhdmObjectType.ContAssign).Single().GetFieldRef("Rhs")!.GetFieldRef("Actual_group")!.Name,"P");
});

RunTest("inner_applied_base_preserves_outer_formals", () =>
{
    const string src="class Parent #(type U); U data; endclass "+
        "class Box #(type T=int); class Child extends Parent#(T); T extra; endclass endclass "+
        "module t; Box#(bit [8:0])::Child a; Parent#(bit [8:0]) b; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"applied.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "applied base");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var types=graph.GetFactory(UhdmObjectType.ClassDefn).ToDictionary(c=>c.Name);
    var child=types["Box#(bit[8:0])::Child"];
    var owner=child.GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
    AssertTrue(owner==types["Parent#(bit[8:0])"],"lost application");
    AssertEq(child.GetFieldList("Variables").Single().GetFieldInt("VpiSize"),9L);
    foreach(string bad in new[]{"Parent#(missing)","Parent#(.Q(int))","Parent#(3)"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("Parent#(T)",bad),"applied.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_CLASS_BASE"),bad);
    }
});

RunTest("qualified_inner_base_and_lexical_type", () =>
{
    const string src="class Base; class C; int bias; endclass endclass "+
        "class Child #(type T=string) extends Base; class C extends Base::C; T data; endclass endclass "+
        "module t; Child#()::C a; Child#(string)::C b; Child#(int)::C c; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"nested.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "nested class");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var types=graph.GetFactory(UhdmObjectType.ClassDefn).ToDictionary(c=>c.Name);
    AssertEq(types.Count,6);
    foreach(string name in new[]{"Child::C","Child#(int)::C"})
    {
        var cls=types[name];
        var owner=cls.GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn");
        AssertTrue(owner==types["Base::C"],"lost enclosing class");
        AssertEq(cls.GetFieldList("Variables").Single().ObjectType,name=="Child::C" ? UhdmObjectType.StringVar : UhdmObjectType.IntVar);
    }
    foreach(string bad in new[]{"Missing::C","Base::Missing","Child::C"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("extends Base::C","extends "+bad),"nested.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_"),bad);
    }
});

RunTest("abstract_method_prototype_retains_class_actual", () =>
{
    const string src="class Row #(type T,int N=0); T x; endclass "+
        "virtual class Base #(type T=int,int N=0); pure virtual function int read(Row#(T,N) item); endclass "+
        "module t; Base#(bit,9) view; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"proto.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "pure method");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="Base#(bit,9)");
    var method=cls.GetFieldList("Task_funcs").Single();
    AssertTrue(method.GetFieldBool("VpiVirtual") && method.GetFieldRef("Stmt")==null,"pure prototype");
    AssertEq(cls.GetFieldList("Attributes").Single(a=>a.Name=="vfe.pure_method.1").GetFieldString("VpiValue"),"read");
    var parameter=method.GetFieldList("Io_decls").Single();
    AssertEq(parameter.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!.Name,"Row#(bit,9)");
    foreach(string bad in new[]{src.Replace("virtual class Base","class Base"),src.Replace("item);","item); pure virtual function int read();")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"proto.sv")],new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_CLASS_MEMBER"),bad);
    }
});

RunTest("package_class_vector_uses_caller_and_lexical_defaults", () =>
{
    const string src="package bank; typedef bit [2:0] Word; "+
        "class Cell #(type T=Word,int W=3); T data; bit [W-1:0] mask; endclass endpackage "+
        "module t; typedef bit [12:0] Word; localparam int W=11; class Cell; int wrong; endclass "+
        "bank::Cell#(.W(W),.T(Word)) a; bank::Cell#(Word,11) b; bank::Cell#() c; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"qualified.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "qualified class");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var vars=graph.GetFactory(UhdmObjectType.ClassVar).ToDictionary(v=>v.Name);
    UhdmNode Owner(string key)=>vars[key].GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
    AssertTrue(Owner("a")==Owner("b") && Owner("a")!=Owner("c"),"package identity");
    foreach(string key in new[]{"a","c"})
    {
        var fields=Owner(key).GetFieldList("Variables").ToDictionary(v=>v.Name);
        AssertEq(fields["data"].GetFieldInt("VpiSize"),key=="a" ? 13L : 3L);
        AssertEq(fields["mask"].GetFieldInt("VpiSize"),key=="a" ? 11L : 3L);
    }
    foreach(string bad in new[]{"missing::Cell#(Word,11)","bank::Cell#(.X(3))","bank::Cell#(Word,missing)","bank::Cell#(Word,0)"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("bank::Cell#(Word,11)",bad),"qualified.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT"),bad);
    }
});

RunTest("only_referenced_template_helpers_are_published", () =>
{
    const string src="class Source; static int x=3; endclass "+
        "class Lookup #(type T); static function int read(); return T::x; endfunction endclass "+
        "class Wrapper #(type S=int); typedef Lookup#(S) helper; static function int read(); return helper::read(); endfunction endclass "+
        "module t; initial $display(Wrapper#(Source)::read()); endmodule";
    foreach(bool live in new[]{false,true})
    {
        var tree=SyntaxTree.FromText(live ? src.Replace("endmodule","Wrapper#() w; endmodule") : src,"reach.sv");
        var result=UhdmElaborator.ElaborateResult([tree],new ElaborationOptions{TopModule="t"});
        AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "reach");
        var graph=UhdmDatabase.Load(db!.ToPackedBytes());
        var classes=graph.GetFactory(UhdmObjectType.Design).Single().GetFieldList("AllClasses").Select(c=>c.Name).ToHashSet();
        AssertTrue(classes.Contains("Wrapper#(Source)") && classes.Contains("Lookup#(Source)"),"lost static call");
        AssertEq(classes.Contains("Wrapper"),live);
        AssertEq(classes.Contains("Lookup#(int)"),live);
    }
});

RunTest("typedef_key_default_scope_and_identity", () =>
{
    const string src="typedef bit [7:0] Key; class Map #(type K=Key); int entries[K]; endclass "+
        "module t; typedef bit [0:7] Key; Map a; Map#(bit [7:0]) b; Map#(Key) c; Map#(logic [7:0]) d; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"keys.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "key");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var classes=graph.GetFactory(UhdmObjectType.Design).Single().GetFieldList("AllClasses").ToDictionary(c=>c.Name);
    AssertEq(classes.Count,3);
    foreach(string name in new[]{"Map","Map#(bit[0:7])","Map#(logic[7:0])"})
    {
        var cls=classes[name];
        var map=cls.GetFieldList("Variables").Single().GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
        var key=map.GetFieldRef("Index_typespec")!.GetFieldRef("Actual_typespec");
        AssertTrue(key!=null && key==cls.GetFieldList("Parameters").Single().GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec"),name);
    }
    foreach(string alias in new[]{"int Key[2]","int Key[string]","int unsigned Key[2]"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("bit [7:0] Key",alias),"keys.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT"),alias);
    }
});

RunTest("mixed_class_formals_converted_in_declaration_order", () =>
{
    const string src="class P #(type T=int, byte A=0, int B=A); T d; endclass "+
        "module t; P#(.A(255),.T(bit)) p; P#(bit,-1,-1) q; P#(bit,0) r; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"mixed.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "mixed");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var classes=graph.GetFactory(UhdmObjectType.ClassDefn).ToDictionary(c=>c.Name);
    AssertEq(classes.Count,3);
    var ports=classes["P#(bit,-1,-1)"].GetFieldList("Parameters");
    AssertEq(string.Join(",",ports.Select(p=>p.Name)),"T,A,B");
    AssertEq(ports[1].GetFieldInt("VpiSize"),8L);
    AssertEq(ports[2].GetFieldInt("VpiSize"),32L);
    foreach(string bad in new[]{".T(5)",".A(int)",".A(1),.A(2)",".X(8)","bit,1,2,3","bit,missing"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("bit,0",bad),"mixed.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT"),bad);
    }
});

RunTest("formal_base_precedes_lexical_name", () =>
{
    const string src="class T; int wrong; endclass class Owner; static int word; endclass "+
        "class Leaf #(type T=Owner) extends T; endclass "+
        "module t; Leaf#(Owner) h; initial Leaf#(Owner)::word=7; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"base.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "formal base");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="Leaf");
    var owner=cls.GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
    AssertEq(owner.Name,"Owner");
    AssertTrue(graph.GetFactory(UhdmObjectType.RefObj).Any(r=>r.GetFieldRef("Actual_group")==owner.GetFieldList("Variables").Single()),"static link");
    foreach(string bad in new[]{"int","logic","bit"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("Leaf#(Owner) h","Leaf#("+bad+") h"),"base.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_CLASS_BASE"),bad);
    }
});

RunTest("class_type_pairs_are_ordered", () =>
{
    const string src="class X; endclass class Y; endclass "+
        "class Duo #(type A=X,type B=A); A x; B y; endclass "+
        "module t; Duo a; Duo#(X,X) b; Duo#(.B(Y),.A(X)) c; Duo#(X,Y) d; Duo#(Y,X) e; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"duo.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "two nominal types");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var vars=graph.GetFactory(UhdmObjectType.ModuleInst).Single().GetFieldList("Variables").ToDictionary(v=>v.Name);
    UhdmNode Owner(string key)=>vars[key].GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
    AssertTrue(Owner("a")==Owner("b") && Owner("c")==Owner("d") && Owner("d")!=Owner("e") && Owner("d")!=Owner("a"),"type ordering");
    foreach(string bad in new[]{".A(X),.A(Y)","X,missing","Y,3","X,Y,X",".Missing(X)"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("X,Y) d",bad+") d"),"duo.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT"),bad);
    }
});

RunTest("package_class_actuals_see_caller", () =>
{
    const string src="package bank; class Cell #(int W=1); bit [W-1:0] data; endclass "+
        "typedef bank::Cell#(7) Stored; endpackage "+
        "module t; localparam int W=11; class Cell #(int W=2); int x; endclass "+
        "bank::Stored a; bank::Cell#(W) b; bank::Cell#(7) c; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"bank.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "qualified class");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var vars=graph.GetFactory(UhdmObjectType.ClassVar).ToDictionary(v=>v.Name);
    UhdmNode Owner(string key)=>vars[key].GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
    AssertTrue(Owner("a")==Owner("c") && Owner("a")!=Owner("b"),"package alias identity");
    AssertEq(Owner("b").GetFieldList("Variables").Single().GetFieldInt("VpiSize"),11L);
    foreach(string bad in new[]{"missing::Cell#(7)","bank::missing#(7)","bank::Cell#(.X(7))"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("bank::Cell#(7) c",bad+" c"),"bank.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT"),bad);
    }
});

RunTest("class_forwarding_uses_applied_base", () =>
{
    const string src="class Row #(parameter W=3); bit [W-1:0] data; endclass "+
        "class Sub #(int N) extends Row#(N); endclass "+
        "module t; Sub#(11) wide; Sub#(6) narrow; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"row.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "base width");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach(int width in new[]{6,11})
    {
        var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="Sub#("+width+")");
        var owner=cls.GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
        AssertEq(owner.GetFieldList("Variables").Single().GetFieldInt("VpiSize"),(long)width);
    }
    foreach(string bad in new[]{"Row#(missing)","Row#(.bad(N))","Row#(N,2)","Sub#(N)"})
    {
        var failed=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("Row#(N)",bad),"row.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!failed.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_"),bad);
    }
});

RunTest("typed_class_constant_owners", () =>
{
    const string src="module t; localparam int K=93; virtual class C #(int N); localparam int K=N; "+
        "static function int read(); return K; endfunction endclass typedef C#(7) A; typedef C#(9) B; "+
        "localparam int P=A::K+B::read(); localparam int Q=P+A::K; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"owner.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "class parameters");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var mod=graph.GetFactory(UhdmObjectType.ModuleInst).Single();
    foreach(var (name,value) in new[]{("P",16),("Q",23)})
        AssertEq(mod.GetFieldList("Parameters").Single(p=>p.Name==name).GetFieldString("VpiValue"),"INT:"+value);
    foreach(string bad in new[]{"A::missing","A::K2","C#(unbound)::K","A::read(1)"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("B::read()",bad),"owner.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_"),bad);
    }
});

RunTest("value_class_identity_in_lexical_scope", () =>
{
    const string src="class Cell #(int P=2); bit [P-1:0] outer; endclass "+
        "module t; class Cell #(logic [3:0] P=4'd1); bit [P-1:0] inner; endclass "+
        "Cell#(6) a; Cell#(.P(8'h16)) b; Cell#(1) c; Cell d; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"cells.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "scoped class");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var vars=graph.GetFactory(UhdmObjectType.ClassVar).ToDictionary(v=>v.Name);
    UhdmNode Owner(string key)=>vars[key].GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
    AssertTrue(Owner("a")==Owner("b") && Owner("c")==Owner("d") && Owner("a")!=Owner("c"),"canonical actual");
    var field=Owner("a").GetFieldList("Variables").Single();
    AssertEq(field.Name,"inner");
    AssertEq(field.GetFieldInt("VpiSize"),6L);
    foreach(string bad in new[]{"4'bx101","unknown",".Q(3)","2,4","1+unknown"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("Cell#(6)","Cell#("+bad+")"),"cells.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT"),bad);
    }
});

RunTest("implicit_loop_aliases_are_optional", () =>
{
    const string src="module S; int d[3]; endmodule module F; generate "+
        "begin for(genvar i=0;i<2;i++) begin : lane S leaf(); end end "+
        "begin for(genvar j=0;j<2;j++) begin : lane S leaf(); end end endgenerate endmodule "+
        "module t; F f(); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"wrappers.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "separate generated wrappers");
    AssertTrue(db!.GetFactory(UhdmObjectType.ModuleInst).Count(x=>x.Name=="leaf")==4,"four physical children");
});

RunTest("generated_banks_bind_without_declaration_order_dependency", () =>
{
    const string src="module S; bit[7:0] data[4]; endmodule module F; "+
        "for(genvar i=0;i<2;i++) begin : lane if (1) begin : b S s(); end end endmodule "+
        "module t; initial begin f.lane[0].b.s.data[1]=8; f.lane[1].b.s.data[1]=9; end F f(); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"bank.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "generated banks");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var writes=graph.GetFactory(UhdmObjectType.Assignment).Select(a=>a.GetFieldRef("Lhs")!.GetFieldRef("Actual_group")).ToList();
    AssertTrue(writes.Count==2 && writes.All(x=>x?.ObjectType==UhdmObjectType.ArrayVar) &&
        !ReferenceEquals(writes[0],writes[1]),"distinct physical arrays");
});

RunTest("array_initializer_distinguishes_words_from_axes", () =>
{
    const string src="module t; bit [1:0] a[2]={{1'b1,1'b0},{1'b0,1'b1}}; endmodule";
    foreach(string bad in new[]{"1","x","1'bz","1'bx"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("1'b1",bad),"init.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED_ARRAY_INITIALIZER"),bad);
    }
    var ok=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"init.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(ok.TryGetValue(out var db,out var error),error?.Message ?? "packed leaves");
    var words=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ArrayVar).Single().GetFieldRef("Expr")!.GetFieldList("Operands");
    AssertTrue(words.Count==2 && words.All(v=>v.GetFieldInt("VpiSize")==2),"word count and width");
});

RunTest("parameter_slice_cannot_default_on_bad_bounds", () =>
{
    foreach(string range in new[]{"0+:2","4+:2","2+:0","2+:3","3:2","2+:n","4+:64'h7fffffffffffffff"})
    {
        string src="module t; int n; localparam int a[1:4]='{1,2,3,4}; localparam int b[2]=a["+range+"]; endmodule";
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"slice.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_CONST_ARRAY_SLICE"),range);
    }
});

RunTest("array_connection_rejects_bad_slices", () =>
{
    string src="module Leaf(input bit [1:0] a); endmodule module t; bit [7:0] bus; int i; Leaf u[2](bus[6:3]); endmodule";
    foreach(string actual in new[]{"bus[3:6]","bus[8:5]","bus[i+:3]","bus[6:4]","{bus[7:5],bus[1:0]}"})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("bus[6:3]",actual),"slice.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_INSTANCE_PORT_WIDTH"),actual);
    }
    foreach(string actual in new[]{"bus[6:3]","bus[i+:4]","{bus[7:5],bus[1]}","{2{bus[7:6]}}"})
    {
        var good=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("bus[6:3]",actual),"slice.sv")],new ElaborationOptions{TopModule="t"});
        AssertTrue(good.TryGetValue(out _,out var whyGood),whyGood?.Message ?? actual);
    }
});

RunTest("module_instances_are_distinct_and_indexed", () =>
{
    const string src="module Leaf(input bit [2:0] a, output wire [2:0] y); assign y=a; endmodule "+
        "module t; bit [2:0] d[3:2]; wire [2:0] q[7:8]; Leaf x[2](d,q); initial $display(x[0].y); endmodule";
    var r=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"array.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(r.TryGetValue(out var db,out var why),why?.Message ?? "instance array");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    for(int i=0;i<2;i++)
    {
        var child=graph.GetFactory(UhdmObjectType.ModuleInst).Single(x=>x.Name=="x["+i+"]");
        foreach(var port in child.GetFieldList("Ports"))
        {
            var high=port.GetFieldRef("High_conn")!;
            int index=port.Name=="a" ? 3-i : 7+i;
            AssertTrue(high.ObjectType==UhdmObjectType.BitSelect &&
                high.GetFieldRef("VpiIndex")!.GetFieldString("VpiValue").EndsWith(":"+index),child.Name+"."+port.Name);
        }
    }
    var bad=src.Replace("d[3:2]","d[4:2]");
    var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"badarray.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(!invalid.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_INSTANCE_PORT_WIDTH"),"wrong depth");
});

RunTest("array_instance_connections_share_scalar_rules", () =>
{
    const string src="interface B(input bit clk,input bit [2:0] data);endinterface "+
        "module t; bit clk; bit [2:0] data; B b[2](.*, .data()); B c[2](,data); B d[2](.clk,.data); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"port.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "array");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach(var name in new[]{"b","c","d"})
        for(int i=0;i<2;i++)
        {
            var instance=graph.GetFactory(UhdmObjectType.ModuleInst).Single(x=>x.Name==name+"["+i+"]");
            UhdmNode? Source(string port)=>instance.GetFieldList("Ports").Single(x=>x.Name==port).GetFieldRef("High_conn");
            AssertTrue(name=="c" ? Source("clk")==null : Source("clk")?.Name=="clk",instance.Name+" clock");
            AssertTrue(name=="b" ? Source("data")==null : Source("data")?.Name=="data",instance.Name+" data");
        }
    var bad=src.Replace("bit [2:0] data; B","bit [3:0] data; B");
    var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"width.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(!invalid.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_INSTANCE_PORT_WIDTH"),"mismatched width");
});

RunTest("modport_alias_keeps_storage_path", () =>
{
    const string src="interface B; logic [6:0] raw; modport mp(input .view(raw)); endinterface "+
        "module leaf(B.mp p); initial if(p.view==1) $stop; endmodule module t; B b(); leaf u(b.mp); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "view");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var port=graph.GetFactory(UhdmObjectType.Port).Single(x=>x.Name=="p.view");
    AssertEq(port.GetFieldRef("High_conn")!.GetFieldString("VpiFullName"),"b.raw");
    foreach(var bad in new[]{src.Replace("view(raw)","view(raw+1)"),src.Replace("if(p.view==1) $stop","p.view=0")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad)],new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_MODPORT"),bad);
    }
});

RunTest("literal_format_keeps_enum_declaration", () =>
{
    const string src="module t; typedef enum bit[3:0]{Apple=6} Fruit; typedef enum bit[3:0]{Rose=6} Flower; "+
        "initial $display(\"%p:%p:%0d\",Apple,Rose,4'd6); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"literal.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "literal");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var args=graph.GetFactory(UhdmObjectType.SysTaskCall).Single(x=>x.Name=="$display").GetFieldList("Tf_call_args");
    string? Label(int i)=>args[i].GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldList("Enum_consts").SingleOrDefault()?.Name;
    AssertTrue(Label(1)=="Apple" && Label(2)=="Rose" && Label(3)==null,"same bits, separate labels");
});

RunTest("sequence_input_keeps_default_cardinality", () =>
{
    const string src="module t; function int f(input bit [3:0] q[$]={4'hf}); return q[0]; endfunction "+
        "task g(input int x[]={}); endtask endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"formal.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "formal");
    var ios=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.IoDecl);
    var q=ios.Single(x=>x.Name=="q");
    var x=ios.Single(x=>x.Name=="x");
    AssertTrue(q.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldInt("VpiArrayType")==UhdmVpi.VpiQueueArray,"queue");
    AssertTrue(x.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldInt("VpiArrayType")==UhdmVpi.VpiDynamicArray,"dynamic");
    AssertTrue(q.GetFieldRef("Expr")!.GetFieldList("Operands").Count==1 && x.GetFieldRef("Expr")!.Name=="__empty_queue__","cardinality");
    foreach(var bad in new[]{"[$:4]"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("[$]",bad),"formal.sv")],new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_SEQUENCE_FORMAL"),bad);
    }
});

RunTest("enum_method_chains_keep_declared_field_type", () =>
{
    const string src="module t; typedef enum bit[2:0]{A=6,B=3} E; typedef struct packed {E dir;bit x;} S; "+
        "S s; string tag; initial tag=s.dir.next(2).prev.name(); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"path.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "field");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var name=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single(x=>x.Name=="name");
    var prev=name.GetFieldRef("Prefix")!;
    var next=prev.GetFieldRef("Prefix")!;
    var part=next.GetFieldRef("Prefix")!;
    var type=graph.GetFactory(UhdmObjectType.EnumTypespec).Single();
    AssertTrue(prev.Name=="prev" && next.Name=="next" && part.ObjectType==UhdmObjectType.PartSelect,"prefix");
    AssertTrue(new[]{prev,next,part}.All(x=>x.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")==type),"identity");
    foreach(var bad in new[]{"next(1,2)","name(3)","prev(.step(4))","num(2)"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("next(2).prev.name()",bad),"bad.sv")],
            new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_ENUM_METHOD"),bad);
    }
});

RunTest("constant_function_enum_type_survives_chains", () =>
{
    const string src="module t; typedef enum int {A=17,B=2,C=10} E; function automatic E turn(E e); "+
        "E v; v=e.prev(5); return v.next; endfunction localparam E out=turn(A); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"steps.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "enum");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var value=graph.GetFactory(UhdmObjectType.Parameter).Single(x=>x.Name=="out").GetFieldRef("Expr")!.GetFieldString("VpiValue");
    AssertTrue(value.EndsWith(":10"),value);
    const string names="module t; typedef enum int {Green=7,Yellow=1,Red=8} E; "+
        "function automatic string tint(E code); return code.next.name; endfunction "+
        "localparam string stop_name=tint(Yellow); initial $display(stop_name); endmodule";
    var text=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(names)],new ElaborationOptions{TopModule="t"});
    AssertTrue(text.TryGetValue(out var strings,out var fail),fail?.Message ?? "enum name");
    AssertTrue(UhdmDatabase.Load(strings!.ToPackedBytes()).GetFactory(UhdmObjectType.Constant)
        .Any(c=>c.GetFieldString("VpiValue")=="STRING:Red"),"name did not survive string parameter");
    foreach(var bad in new[]{"prev(1,2)","first(1)","next(unbound)"})
    {
        var malformed=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("prev(5)",bad),"steps.sv")],new ElaborationOptions{TopModule="t"});
        AssertTrue(!malformed.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_ENUM_METHOD"),bad);
    }
});

RunTest("enum_order_is_declaration_order", () =>
{
    const string src="module t; typedef enum int {Top=13,Middle=1,Bottom=7} E; E e; int hist[e.num]; int a,b; string s; "+
        "initial begin a=e.first(); b=e.last; s=e.last().name(); end endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "order");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var values=graph.GetFactory(UhdmObjectType.Assignment).Select(x=>x.GetFieldRef("Rhs")!.GetFieldString("VpiValue")).ToArray();
    AssertTrue(values.Length==3 && values[0].EndsWith(":13") && values[1].EndsWith(":7") && values[2]=="STRING:Bottom",string.Join(",",values));
    var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("e.num","e.num(1)"))],new ElaborationOptions{TopModule="t"});
    AssertTrue(!bad.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE"),"folded unexpected argument");
});

RunTest("enum_class_actuals_use_nominal_identity", () =>
{
    const string src="typedef enum bit {A,B} E; typedef enum bit {C,D} F; class Pool #(type K=E); int values[K]; endclass "+
        "module t; typedef E Alias; Pool p; Pool#(Alias) q; Pool#(F) other; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "enum");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var classes=graph.GetFactory(UhdmObjectType.Design).Single().GetFieldList("AllClasses");
    AssertEq(classes.Count,2);
    foreach(var cls in classes)
    {
        var ts=cls.GetFieldList("Variables").Single().GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
        var key=ts.GetFieldRef("Index_typespec")!.GetFieldRef("Actual_typespec")!;
        AssertEq(key.GetFieldList("Enum_consts")[0].Name,cls.Name=="Pool" ? "A" : "C");
    }
    var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("type K=E","type K=Missing"))],new ElaborationOptions{TopModule="t"});
    AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT"),"unknown default");
});

RunTest("class_vector_formal_is_the_associative_index", () =>
{
    const string src="class Table #(type K); int values[K]; endclass module t; typedef bit [78:0] A; "+
        "Table#(A) x; Table#(bit [78:0]) y; Table#(logic [64:0]) z; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "table");
    var roots=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Design).Single().GetFieldList("AllClasses");
    AssertEq(roots.Count,2);
    foreach(var cls in roots)
    {
        var field=cls.GetFieldList("Variables").Single();
        AssertEq(field.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiAssocArray);
        var key=field.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Index_typespec")!.GetFieldRef("Actual_typespec");
        AssertTrue(ReferenceEquals(key,cls.GetFieldList("Parameters").Single().GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")),"key detached");
        AssertEq(key!.ObjectType,cls.Name=="Table#(bit[78:0])" ? UhdmObjectType.BitTypespec : UhdmObjectType.LogicTypespec);
    }
    foreach(var supported in new[]{"logic [3:0][1:0]","shortint unsigned"})
    {
        var pos=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("logic [64:0]",supported))],new ElaborationOptions {TopModule="t"});
        AssertTrue(pos.TryGetValue(out var pdb,out var perr),perr?.Message ?? supported);
        var pCls=UhdmDatabase.Load(pdb!.ToPackedBytes()).GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name.StartsWith("Table#(",StringComparison.Ordinal) && c.Name!="Table#(bit[78:0])");
        var pKey=pCls.GetFieldList("Variables").Single().GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Index_typespec")!.GetFieldRef("Actual_typespec");
        AssertTrue(ReferenceEquals(pKey,pCls.GetFieldList("Parameters").Single().GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")),supported+" key detached");
    }
    // A chandle is a type argument like any other, but not yet an associative index.
    foreach(var (invalid,code) in new[]{("bit [missing:0]","VFE_UNSUPPORTED_CLASS_ARGUMENT"),("logic [3:0][1:0][1:0]","VFE_UNSUPPORTED_CLASS_ARGUMENT"),("chandle","VFE_UNSUPPORTED_ARRAY_SHAPE")})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("logic [64:0]",invalid))],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var err) && err!.Message.Contains(code),invalid);
    }
});

RunTest("required_class_actual_forwarded_to_concrete_base", () =>
{
    const string src="class A #(type T); T x; endclass class B #(type T) extends A#(T); endclass "+
        "module t; B#(A#(int)) b; B#(.T(A#(.T(int)))) c; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "forward");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var roots=graph.GetFactory(UhdmObjectType.Design).Single().GetFieldList("AllClasses");
    AssertEq(roots.Count,3);
    var inherited=roots.Single(c=>c.Name=="B#(A#(int))").GetFieldRef("Extends")!
        .GetFieldRef("Class_typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn");
    AssertTrue(ReferenceEquals(inherited,roots.Single(c=>c.Name=="A#(A#(int))")),"wrong base");
    foreach(var malformed in new[]{"B","B#()","B#(A)","B#(A#())","B#(.X(int))","B#(unknown)"})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("B#(A#(int))",malformed))],new ElaborationOptions{TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT"),malformed);
    }
});

RunTest("default_template_only_executable_when_reached", () =>
{
    const string src="class Entry; int value; endclass class C #(type T=int); T item; static function int f(); return 7; endfunction endclass "+
        "module t; C#(Entry) a; int n; initial n=8; endmodule";
    foreach (var (use,live) in new[]{("int n; initial n=8;",false),("C#() b;",true),("int n; initial n=C#()::f();",true),("C#(int) c;",true)})
    {
        var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("int n; initial n=8;",use))],new ElaborationOptions{TopModule="t"});
        AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "default");
        var graph=UhdmDatabase.Load(db!.ToPackedBytes());
        var roots=graph.GetFactory(UhdmObjectType.Design).Single().GetFieldList("AllClasses");
        AssertTrue(graph.GetFactory(UhdmObjectType.ClassDefn).Any(c=>c.Name=="C"),"declaration lost");
        AssertTrue(roots.Any(c=>c.Name=="C#(Entry)"),"specialization lost");
        AssertEq(roots.Any(c=>c.Name=="C"),live);
    }
});

RunTest("static_member_resolves_qualified_owner", () =>
{
    const string src="package p; class R; static function int next(); return 3; endfunction endclass endpackage "+
        "class Outer; class R; static function int next(); return 5; endfunction endclass endclass "+
        "module t; int n; initial n=p::R::next()+Outer::R::next(); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"owner.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "owner");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach (var receiver in new[]{"p::R","Outer::R"})
        AssertEq(graph.GetFactory(UhdmObjectType.FuncCall).Single(c=>c.Name==receiver+"::next").GetFieldRef("Function")!.Parent!.Name,receiver);
    var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("p::R::next","p::R::missing"),"owner.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(!invalid.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_CLASS_MEMBER"),"unbound qualified method");
});

RunTest("static_member_uses_actual_class", () =>
{
    const string src="class C #(int W=4); static int hits; static function int count(); return W; endfunction function int other(); return 0; endfunction endclass "+
        "module t; localparam int K=9; int n; initial begin n=C#(K)::count(); n=C#(9)::hits; C#(3)::count(); end endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"call.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "static");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach (var width in new[]{9,3})
    {
        string owner="C#("+width+")";
        var call=graph.GetFactory(UhdmObjectType.FuncCall).Single(n=>n.Name==owner+"::count");
        AssertEq(call.GetFieldRef("Function")!.Parent!.Name,owner);
    }
    AssertEq(graph.GetFactory(UhdmObjectType.RefObj).Single(n=>n.Name=="C#(9)::hits").GetFieldRef("Actual_group")!.Parent!.Name,"C#(9)");
    foreach (var (bad,code) in new[]{("other","VFE_INSTANCE_REQUIRED"),("missing","VFE_CLASS_MEMBER")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("K)::count","K)::"+bad),"call.sv")],new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var err) && err!.Message.Contains(code),bad);
    }
});

RunTest("class_record_parameters_preserve_all_bits", () =>
{
    const string src="package p; typedef struct packed { int w; longint rest; } config_t; endpackage "+
        "class C #(parameter p::config_t X); typedef logic [X.w-1:0] data_t; endclass "+
        "module t; localparam p::config_t A='{7,1}, B='{13,1}; localparam bit [95:0] wrong='1; "+
        "typedef C#(A)::data_t U; typedef C#(.X(B))::data_t V; localparam int N=$bits(U); localparam int M=$bits(V); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"conf.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "config");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach (var (name,width) in new[]{("N",7),("M",13)})
        AssertEq(graph.GetFactory(UhdmObjectType.Parameter).Single(p=>p.Name==name).GetFieldRef("Expr")!.GetFieldString("VpiValue"),"INT:"+width);
    foreach (var bad in new[]{"wrong","missing","1",".Y(B)",""})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("C#(A)","C#("+bad+")"),"conf.sv")],new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT"),"accepted "+bad);
    }
});

RunTest("class_actuals_cache_by_value_and_vector_shape", () =>
{
    const string src="class C #(parameter int W=1); typedef logic [W-1:0] U; endclass class D #(type T=logic); typedef struct packed {T x;} R; endclass module t; localparam int W=5+3; C#(8) a; C#(.W(W)) b; typedef logic [7:0] A; typedef logic [0:7] B; typedef D#(A)::R X; typedef D#(B)::R Y; typedef D#(logic[7:0])::R Z; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"actual.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "actual");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var names=graph.GetFactory(UhdmObjectType.ClassDefn).Select(x=>x.Name).ToArray();
    AssertEq(names.Length,5);
    foreach (var name in new[]{"C","C#(8)","D","D#(logic[7:0])","D#(logic[0:7])"})
        AssertTrue(names.Contains(name),name);
    foreach (var bad in new[]{src.Replace(".W(W)",".W(absent)"),src.Replace("D#(A)","D#(unknown)")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"actual.sv")],new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT"),"invalid actual");
    }
});

RunTest("class_member_types_follow_specialization", () =>
{
    const string src="class C #(parameter int W=2, localparam type T=logic [W-1:0]); typedef struct packed {T a,b;} P; endclass module t; typedef bit P; typedef C#(5) A; typedef A::P First; typedef C#(7)::P Second; localparam int N=$bits(First); localparam int M=$bits(Second); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"schema.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "schema");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach (var (name,width) in new[]{("N",10),("M",14)})
        AssertEq(graph.GetFactory(UhdmObjectType.Parameter).Single(p=>p.Name==name).GetFieldRef("Expr")!.GetFieldString("VpiValue"),"INT:"+width);
    foreach (var bad in new[]{"A::Q","C#(5)::Q","C#(.T(int))::P"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("A::P",bad),"schema.sv")],new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var err) && (err!.Message.Contains("VFE_CLASS_TYPE") || err.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT")),bad);
    }
});

RunTest("constant_array_pattern_placement", () =>
{
    const string src="module t; localparam int A[4:2]='{5,8,9}; localparam int B[1:4]='{2:A[4:3],default:1}; localparam int RESULT=B[1]*1000+B[2]*100+B[3]*10+B[4]; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"placement.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "placement");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var answer=graph.GetFactory(UhdmObjectType.Parameter).Single(v=>v.Name=="RESULT");
    AssertEq(answer.GetFieldRef("Expr")!.GetFieldString("VpiValue"),"INT:1851");
    foreach (var bad in new[]{"2:A[4:3],3:9,default:0","5:7,default:1","4:A,default:2","1:A[5:4],default:1",
                             "2:A[2:4],default:0","default:3,default:4","1:A","A,1,2"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("2:A[4:3],default:1",bad),"placement.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_CONST_ARRAY_PATTERN"),bad);
    }
});

RunTest("record_type_key_precedence", () =>
{
    const string src="module t; typedef int word_t; typedef struct packed { int a; int b; int unsigned c; byte d; } S; S s; initial s='{word_t:1,a:7,int:2,byte:3,default:4}; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"keys.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "type keys");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var args=graph.GetFactory(UhdmObjectType.Assignment).Single().GetFieldRef("Rhs")!.GetFieldList("Operands");
    AssertEq(string.Join(",",args.Select(a=>a.GetFieldList("Operands").Single().GetFieldString("VpiValue"))),"INT:7,INT:2,INT:4,INT:3");
    foreach (var bad in new[]{"int:1,a:2,a:3,default:0","int:1","typo:1,default:2","int:1,default:1,default:2"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("word_t:1,a:7,int:2,byte:3,default:4",bad),"keys.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_PACKED_RECORD"),bad);
    }
});

RunTest("interface_type_bits_uses_bound_receiver", () =>
{
    const string source="interface I #(parameter int W=3)(); typedef logic [W-1:0] T; endinterface module t; typedef bit T; I #(12) a[2](); I #(5) b(); localparam int N=$bits(a[1].T); localparam int M=$bits(b.T); localparam int L=$bits(T); initial if ($bits(a[0].T)!=N) $stop; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"bits.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "width");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var parameters=graph.GetFactory(UhdmObjectType.Parameter).Where(p=>p.Name!="W").ToDictionary(p=>p.Name);
    foreach (var (name,n) in new[]{("N",12),("M",5),("L",1)})
        AssertEq(parameters[name].GetFieldRef("Expr")!.GetFieldString("VpiValue"),"INT:"+n);
    AssertTrue(!graph.GetFactory(UhdmObjectType.HierPath).Any(p=>p.Name.EndsWith(".T",StringComparison.Ordinal)),"type path leaked into runtime");
    var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("typedef bit T;","typedef bit T; typedef bit bad;").Replace("initial if","typedef b.bad missing; initial if"),"unknown.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_INTERFACE_TYPE"),"unrelated type captured");
});

RunTest("record_initializer_binds_in_definition_scope", () =>
{
    const string source="module t; parameter int W=12; typedef struct {bit [7:0] x=W;bit [7:0] y;} S; S v; localparam S p='{y:7}; localparam S q='{y:7,default:1}; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"initial.sv")],new ElaborationOptions{TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "defaults");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var v=graph.GetFactory(UhdmObjectType.StructVar).Single(m=>m.Name=="v");
    var parameters=graph.GetFactory(UhdmObjectType.Parameter).ToDictionary(n=>n.Name);
    foreach (var (node,expected) in new[]{(v,0xc00),(parameters["p"],0xc07),(parameters["q"],0x107)})
    {
        var expr=node.GetFieldRef("Expr")!;
        AssertEq(expr.GetFieldInt("VpiSize"),16L);
        AssertEq(Convert.ToInt32(expr.GetFieldString("VpiValue")[4..],16),expected);
    }
    foreach (var missing in new[]{"x=absent","x=missing+1"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("x=W",missing),"initial.sv")],new ElaborationOptions{TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_RECORD_DEFAULT"),missing);
    }
});

RunTest("packed_record_patterns_have_per_member_context", () =>
{
    const string src="module t; typedef struct packed {bit a; logic [5:0] b;} S; S s; assign s='{b:3,a:1}; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"fields.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "fields");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var args=graph.GetFactory(UhdmObjectType.ContAssign).Single().GetFieldRef("Rhs")!.GetFieldList("Operands");
    AssertEq(string.Join(",",args.Select(a=>a.GetFieldInt("VpiSize"))),"1,6");
    AssertEq(args[0].GetFieldList("Operands").Single().GetFieldString("VpiValue"),"INT:1");
    foreach (var bad in new[]{"a:1,a:2","a:1","a:1,b:2,c:3","default:1,default:2","1,2,3","3{1}"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("b:3,a:1",bad),"fields.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_PACKED_RECORD"),bad);
    }
});

RunTest("record_field_slice_follows_declared_range", () =>
{
    const string source="module t; typedef struct {logic [7:0] v[1:4]; bit tag;} S; S s; initial s.v[2:3]='{257,2}; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"slice.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "slice");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var stmt=graph.GetFactory(UhdmObjectType.Assignment).Single();
    var lhs=stmt.GetFieldRef("Lhs")!;
    AssertEq(lhs.ObjectType,UhdmObjectType.PartSelect);
    AssertEq(lhs.GetFieldRef("Left_range")!.GetFieldString("VpiValue"),"UINT:23");
    AssertEq(lhs.GetFieldRef("Right_range")!.GetFieldString("VpiValue"),"UINT:8");
    AssertEq(stmt.GetFieldRef("Rhs")!.GetFieldInt("VpiSize"),16L);
    foreach (var bad in new[]{"[3:2]='{1,2}","[0:1]='{1,2}","[2:3]='{1}","[2:3]='{1,missing}","[5]=1"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("[2:3]='{257,2}",bad),"slice.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_RECORD_ARRAY"),bad);
    }
});

RunTest("generate_receiver_does_not_create_implicit_net", () =>
{
    const string source="interface B; logic d; endinterface module sink(B p); endmodule module t; B link(); for(genvar i=0;i<2;i++) begin: stage sink s(link); end endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "scope");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(graph.GetFactory(UhdmObjectType.Port).Count(p=>p.Name=="p.d"),2);
    AssertTrue(!graph.GetFactory(UhdmObjectType.LogicNet).Any(n=>n.Name=="link"),"implicit net shadows link");
});

RunTest("interface_view_resolves_header_and_region", () =>
{
    const string src="interface B(input logic r); generate logic [6:0] d; endgenerate logic h; modport rd(input r,d); endinterface module sink(B.rd p); initial if(p.r && p.d==0) $stop; endmodule module t; B b(1'b1); sink s(b); initial if(b.rd.d!=7) $stop; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src,"port.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "view");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var ports=graph.GetFactory(UhdmObjectType.Port).Where(p=>p.Name.StartsWith("p.",StringComparison.Ordinal)).ToDictionary(p=>p.Name);
    AssertEq(ports.Count,2);
    foreach (var name in new[]{"r","d"})
        AssertEq(ports["p."+name].GetFieldRef("High_conn")!.GetFieldString("VpiFullName"),"b."+name);
    AssertTrue(graph.GetFactory(UhdmObjectType.HierPath).Any(n=>n.Name=="b.d"),"no view storage");
    foreach (var (bad,code) in new[]{(src.Replace("b.rd.d","b.rd.h"),"VFE_MODPORT_MEMBER"),
        (src.Replace("if(p.r && p.d==0) $stop","p.r=0"),"VFE_MODPORT_INPUT_WRITE")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"port.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var err) && err!.Message.Contains(code),code);
    }
});

RunTest("nested_typedef_does_not_rename_actual", () =>
{
    const string source="interface leaf #(parameter int W=1)(); typedef logic [W-1:0] lane_t; endinterface interface hub; leaf #(9) p(); typedef p.lane_t data_t; endinterface module t; hub link(); typedef link.data_t local_t; local_t v; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"chain.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "chain");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var signal=graph.GetFactory(UhdmObjectType.LogicVar).Single(v=>v.Name=="v");
    AssertEq(signal.GetFieldInt("VpiSize"),9L);
    AssertEq(signal.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.Name,"lane_t");
    AssertEq(graph.GetFactory(UhdmObjectType.ModuleInst).Count(m=>m.Name=="p"),1);
    var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("p.lane_t","p.other_t"),"chain.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_INTERFACE_TYPE"),"missing nested type");
});

RunTest("constant_record_members_keep_fixed_array_shape", () =>
{
    const string source="typedef struct {int tag; byte x[3:1];} S; module t; localparam S p='{42,'{7,-3,11}}; localparam int r=p.x[2]; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"member.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "member");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var parameters=graph.GetFactory(UhdmObjectType.Parameter).ToDictionary(n=>n.Name);
    AssertEq(parameters["p"].GetFieldInt("VpiSize"),56L);
    var field=graph.GetFactory(UhdmObjectType.TypespecMember).First(m=>m.Name=="x");
    var array=field.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
    AssertEq(array.ObjectType,UhdmObjectType.ArrayTypespec);
    AssertEq(array.GetFieldList("Ranges").Single().GetFieldInt("VpiSize"),3L);
    AssertEq(parameters["r"].GetFieldRef("Expr")!.GetFieldString("VpiValue"),"INT:-3");
    foreach (var bad in new[]{"'{1,2}","'{1,2,3,4}","'{1,missing,3}","'{4{2}}"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("'{7,-3,11}",bad),"member.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_RECORD_ARRAY"),bad);
    }
});

RunTest("fill_cast_differs_from_explicit_bit", () =>
{
    const string source="module t; typedef logic [8:0] T; localparam int a=T'('1); localparam int b=T'(1'b1); localparam int c=9'(('1)); localparam logic [8:0] d[2]='{'1,1'b1}; localparam int e=d[0]-d[1]; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"fill.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "fill");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var parameters=graph.GetFactory(UhdmObjectType.Parameter).ToDictionary(n=>n.Name);
    foreach (var (key,value) in new[]{("a",511),("b",1),("c",511),("e",510)})
        AssertEq(parameters[key].GetFieldRef("Expr")!.GetFieldString("VpiValue"),"INT:"+value);
});

RunTest("elided_interface_headers_end_at_explicit_direction", () =>
{
    const string source="interface bus #(parameter int W=1)(); logic [W-1:0] v; endinterface module u(bus a,b,input logic ready); localparam int n=$bits({a.v,b.v,ready}); endmodule module t; bus #(6) x(); bus #(9) y(); u p(x,y,1'b1); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"elided.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "elided");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var node=graph.GetFactory(UhdmObjectType.ModuleInst).Single(m=>m.Name=="p");
    AssertEq(node.GetFieldList("Parameters").Single(p=>p.Name=="n").GetFieldRef("Expr")!.GetFieldString("VpiValue"),"INT:16");
    var invalid=source.Replace("module t;","interface other; logic x; endinterface module t;").Replace("bus #(9) y();","other y();");
    var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(invalid,"elided.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_INTERFACE_TYPE"),"unrelated second receiver");
});

RunTest("array_actual_checks_axes_before_rebinding", () =>
{
    const string source="module u #(parameter int a[2][3]); localparam int r=a[1][2]; endmodule module t; localparam int b[2][3]='{'{1,2,3},'{4,5,6}}; u #(b) p(); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"rows.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "rows");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var node=graph.GetFactory(UhdmObjectType.ModuleInst).Single(m=>m.Name=="p");
    AssertEq(node.GetFieldList("Parameters").Single(p=>p.Name=="r").GetFieldRef("Expr")!.GetFieldString("VpiValue"),"INT:6");
    foreach (var bad in new[]{source.Replace("a[2][3]","a[3][2]"),source.Replace("a[2][3]","a[131072][2]"),
        source.Replace("#(b)","#('{'{3{1}},'{4,5}})"),source.Replace("#(b)","#('{'{4{2}},'{3,4,5}})"),
        source.Replace("#(b)","#('{'{4,5,6,7},'{2,3,4}})"),source.Replace("#(b)","#('{'{1,2,3},'{4,bad,6}})")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"rows.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_ARRAY_ACTUAL"),bad);
    }
});

RunTest("interface_typedef_requires_exact_specialized_receiver", () =>
{
    const string source="interface bus #(parameter int W=3)(); typedef logic [W-1:0] addr_t; endinterface module t; typedef int absent_t; bus #(9) a[2](); localparam type T=a[1].addr_t; T value; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"bus.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "interface type");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(graph.GetFactory(UhdmObjectType.LogicVar).Single(v=>v.Name=="value").GetFieldInt("VpiSize")==9,"override");
    AssertTrue(graph.GetFactory(UhdmObjectType.ModuleInst).Count(v=>v.Name.StartsWith("a["))==2,"exactly one elaboration per element");
    foreach (var path in new[]{"a[2].addr_t","a[1].absent_t","a.addr_t","z.addr_t","a[0].addr_t[missing:0]"})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("a[1].addr_t",path),"bus.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_INTERFACE_TYPE") && error.Message.Contains("bus.sv:1"),path);
    }
});

RunTest("fixed_return_requires_all_lanes_and_no_external_writes", () =>
{
    const string source="module t; typedef logic [3:0] T[3]; int counter; function automatic T make(); for(int i=0;i<3;i++) make[i]=i+2; endfunction T a; initial a=make(); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"table.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "return");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(graph.GetFactory(UhdmObjectType.Assignment).Any(a=>a.GetFieldRef("Rhs")?.GetFieldList("Operands").Count==3),"three terms");
    // Without one fixed result the function has to run.
    foreach (var live in new[]{source.Replace("i<3","i<2"),source.Replace("for(int","counter++; for(int"),
             source.Replace("i=0","i=counter"),source.Replace("i+2","$urandom")})
        AssertTrue(ElabOk(live,"table.sv").GetFactory(UhdmObjectType.Assignment).Any(a=>a.GetFieldRef("Rhs") is {ObjectType:UhdmObjectType.FuncCall,Name:"make"}),"folded "+live);
});

RunTest("array_parameters_preserve_typed_text_and_reject_mismatches", () =>
{
    const string source="module u #(parameter string labels[2]='{\"\",\"\"}); initial $display(labels[0]); endmodule module t; localparam string a[2]='{\"ordinary-long\",\"x\"}; u #(.labels(a)) x(); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"text.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "text");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    // The array is a variable that nothing can write, and its elements are strings.
    var labels=graph.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="labels");
    AssertTrue(labels.GetFieldBool("VpiConstantVariable") && labels.GetFieldList("Variables").Single().ObjectType==UhdmObjectType.StringVar,"expected constant strings");
    AssertTrue(graph.GetFactory(UhdmObjectType.Constant).Any(c=>c.GetFieldString("VpiValue")=="STRING:ordinary-long"),"expected the given text");
    foreach (var bad in new[]{source.Replace("labels[2]","labels[3]"),source.Replace("labels(a)","labels(7)"),source.Replace("string labels","int labels")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"text.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && (error!.Message.Contains("VFE_ARRAY_ACTUAL") || error.Message.Contains("VFE_UNSUPPORTED_ARRAY_INITIALIZER")),"accepted "+bad);
    }
});

RunTest("instance_array_override_rejects_incompatible_actual", () =>
{
    const string source="module u #(parameter int v[2]='{3,4},parameter int bias=1); localparam int result=v[1]+bias; endmodule module t; localparam int data[2]='{7,8}; u #(data,6) x(); endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"bind.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "bind");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var child=graph.GetFactory(UhdmObjectType.ModuleInst).Single(x=>x.Name=="x");
    AssertEq(child.GetFieldList("Parameters").Single(p=>p.Name=="result").GetFieldRef("Expr")!.GetFieldString("VpiValue"),"INT:14");
    foreach (var bad in new[]{"'{3}","'{1,2,3}","'{3{2}}","7","'{missing,2}"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("#(data,6)","#("+bad+",6)"),"bind.sv")],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_ARRAY_ACTUAL"),"accepted "+bad);
    }
});

RunTest("array_no_ports_never_synthesizes_arguments", () =>
{
    const string source="module t; typedef int T[2]; function static T f; int a=9; f[0]=a; f[1]=4; endfunction localparam int A[2]=f(); localparam int V=A[0]; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"rows.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "rows");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var top=graph.GetFactory(UhdmObjectType.ModuleInst).Single(x=>x.Name=="t");
    AssertEq(top.GetFieldList("Parameters").Single(p=>p.Name=="V").GetFieldRef("Expr")!.GetFieldString("VpiValue"),"INT:0");
    foreach (var bad in new[]{source.Replace("f();","f(2);"),source.Replace("int a=9;","input int a;"),source.Replace("f[1]=4;","")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"rows.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_CONST_ARRAY_CALL"),"unexpected fold "+bad);
    }
});

RunTest("packed_fields_preserve_keys_and_cast_widths", () =>
{
    const string source="module t; logic [1:3][3:0] a; initial a='{3:2,1:4,default:5}; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"lanes.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "packed");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var parts=graph.GetFactory(UhdmObjectType.Assignment).Single().GetFieldRef("Rhs")!.GetFieldList("Operands");
    AssertEq(parts.Count,3);
    foreach (var cast in parts) AssertEq((int)cast.GetFieldInt("VpiSize"),4);
    foreach (var bad in new[]{"3:2,3:4,default:0","4:2,default:1","3:2","1,2","default:2,default:4"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("3:2,1:4,default:5",bad),"lanes.sv")],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_PACKED_PATTERN"),"reject "+bad);
    }
});

RunTest("fixed_pattern_plan_is_complete_before_writes", () =>
{
    const string source="module t; int a[1:0][3:4]; initial a='{2{'{5,9}}}; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"pattern.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "pattern");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var writes=graph.GetFactory(UhdmObjectType.Assignment);
    AssertEq(writes.Count,4);
    AssertEq(string.Join(",",writes.Select(n=>n.GetFieldRef("Lhs")!.GetFieldRef("VpiIndex")!.GetFieldString("VpiValue"))),
        "UINT:2,UINT:3,UINT:0,UINT:1");
    foreach (var bad in new[]{"'{3{'{5,9}}}","'{2{'{5}}}","'{0:'{5,9},0:'{1,2}}","'{9:'{1,2},default:0}"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("'{2{'{5,9}}}",bad),"pattern.sv")],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_FIXED_PATTERN"),"reject "+bad);
    }
});

RunTest("scope_randomization_counts_targets_without_separators", () =>
{
    const string source="""
        module t;
          int a,b,c,d,e,f,g,h,ok;
          int keys[string];
          initial begin
            ok=std::randomize(a,b,c,d,e,f,g,keys);
            std::randomize(a,b,c,d,e);
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"scope.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "scope");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var free=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single(n=>n.Name=="vfe.std.free.1");
    var inputs=free.GetFieldList("Tf_call_args");
    AssertEq(inputs.Count,7);
    AssertEq(inputs[^1].GetFieldRef("Actual_group")!.Name,"keys");
    var task=graph.GetFactory(UhdmObjectType.MethodTaskCall).Single(n=>n.Name=="vfe.std.free.1");
    AssertEq(task.GetFieldList("Tf_call_args").Count,4);
    var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("g,keys","g,h,keys"),"scope.sv")],
        new ElaborationOptions {TopModule="t"});
    AssertTrue(!invalid.TryGetValue(out _,out var issue) && issue!.Message.Contains("VFE_UNSUPPORTED_SCOPE_RANDOMIZE") &&
        issue.Message.Contains("scope.sv:5"),"nine-target call must be diagnosed");
});

RunTest("string_record_queue_keeps_pattern_context", () =>
{
    const string source="""
        typedef struct { string a,b; } R;
        class C;
          R q[$];
          function void put(R item); q.push_back(item); endfunction
        endclass
        module t;
          C obj;
          initial begin
            obj=new;
            obj.put('{"a","b"});
            obj.q.push_front('{"c","d"});
            $display("%s",{"a","b"});
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "record");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var q=graph.GetFactory(UhdmObjectType.ArrayVar).Single(n=>n.Name=="q");
    var layout=q.GetFieldList("Attributes").Single(n=>n.Name=="vfe.string_record.1");
    AssertEq(layout.GetFieldString("VpiValue"),"2");
    var formal=graph.GetFactory(UhdmObjectType.IoDecl).Single(n=>n.Name=="item");
    var element=q.GetFieldList("Variables").Single().GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec");
    AssertTrue(ReferenceEquals(element,formal.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")),"nominal identity");
    var patterns=graph.GetFactory(UhdmObjectType.Operation).Where(n=>n.GetFieldInt("VpiOpType")==UhdmVpi.VpiAssignmentPatternOp).ToList();
    AssertEq(patterns.Count,2);
    AssertTrue(patterns.All(pattern=>pattern.GetFieldList("Operands").Count==2),"argument boundaries");
});

RunTest("fixed_queue_rows_keep_leaf_and_extent", () =>
{
    const string source="""
        module t;
          typedef string row[3:2];
          typedef row messages[$];
          messages q;
          row a;
          initial q.push_back(a);
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "fixed rows");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var q=graph.GetFactory(UhdmObjectType.ArrayVar).Single(n=>n.Name=="q");
    AssertEq(q.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiQueueArray);
    AssertEq(q.GetFieldList("Ranges").Count,0);
    var row=q.GetFieldList("Variables").Single();
    AssertEq(row.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiStaticArray);
    AssertEq(row.GetFieldList("Ranges").Count,1);
    AssertTrue(row.GetFieldList("Variables").Single().ObjectType==UhdmObjectType.StringVar,"string");
    AssertTrue(UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("string row","real row"))],
        new ElaborationOptions {TopModule="t"}).TryGetValue(out _,out var whyReal),whyReal?.Message ?? "real rows");
    foreach(var bad in new[]{source.Replace("[$]","[$:1]")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var issue) && issue!.Message.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE"),"invalid row");
    }
});

RunTest("constant_array_functions_preserve_declared_order", () =>
{
    const string source="""
        module t;
          typedef int result_t[1:0];
          localparam int INPUTS[1:0]='{7,2};
          localparam int A[1:0]=collect(INPUTS,3);
          localparam int B[1:0]=collect_dyn(INPUTS,3);
          function automatic result_t collect(int s[1:0],int offset);
            for(int i=0;i<2;i++) collect[i]=s[i]+offset;
          endfunction
          function automatic result_t collect_dyn(int s[],int offset);
            for(int i=0;i<2;i++) collect_dyn[i]=s[i]+offset;
          endfunction
          localparam int RESULT=A[0]*100+B[0];
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"fold.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "fold");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var answer=graph.GetFactory(UhdmObjectType.ModuleInst).Single(v=>v.Name=="t")
        .GetFieldList("Parameters").Single(v=>v.Name=="RESULT");
    AssertEq(answer.GetFieldRef("Expr")!.GetFieldString("VpiValue"),"INT:510");
    var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("int s[1:0]","int s[2:0]"),"fold.sv")],
        new ElaborationOptions {TopModule="t"});
    AssertTrue(!invalid.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_CONST_ARRAY_CALL"),
        "shape mismatch must not fall through to a zero parameter");
    var partial=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("i<2","i<1"),"fold.sv")],
        new ElaborationOptions {TopModule="t"});
    AssertTrue(!partial.TryGetValue(out _,out var missing) && missing!.Message.Contains("VFE_CONST_ARRAY_CALL fold.sv:4"),
        "partial constant result must be rejected at its call");
});

RunTest("new_array_initializers_are_never_silently_resized", () =>
{
    const string source="""
        module t;
          int a[]=new[3]('{5});
          initial begin
            a=new[2]('{a[0],7});
            a=new[1](a);
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"new.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "new");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var a=graph.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="a");
    AssertTrue(a.GetFieldRef("Expr")?.Name=="__new_array__","lost declaration allocation");
    var single=a.GetFieldRef("Expr")!.GetFieldList("Tf_call_args")[1];
    AssertEq(single.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiAssignmentPatternOp);
    AssertEq(single.GetFieldList("Operands").Count,1);
    var calls=graph.GetFactory(UhdmObjectType.FuncCall).Where(c=>c.Name=="__new_array__").ToArray();
    AssertEq(calls.Length,3);
    AssertTrue(calls.Any(c=>c.GetFieldList("Tf_call_args")[1].GetFieldRef("Actual_group")==a),"copy receiver");
    var filled=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("'{5}","'{default:5}"),"new.sv")],
        new ElaborationOptions {TopModule="t"});
    AssertTrue(filled.TryGetValue(out db,out why),why?.Message ?? "default");
    a=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="a");
    AssertTrue(a.GetFieldRef("Expr")!.GetFieldList("Tf_call_args")[1].GetFieldList("Attributes").Any(x=>x.Name=="vfe.pattern.default.1"),"the value fills every element");
});

RunTest("selected_row_queries_retain_keys_and_replication", () =>
{
    const string source="""
        module t;
          integer m[string][];
          integer w[*][];
          integer a[][]='{3{'{1}}};
          int i,n;
          initial begin
            n=$size(m["a"]);
            n=$high(w[5]);
            n=$right(a[i++]);
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"rows.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "rows");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var init=graph.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="a").GetFieldRef("Expr")!;
    AssertEq(init.GetFieldList("Attributes").Single().Name,"vfe.pattern.repeat_one");
    AssertEq(init.GetFieldList("Operands")[1].GetFieldList("Operands").Count,1);
    var sizes=graph.GetFactory(UhdmObjectType.MethodFuncCall).Where(c=>c.Name=="size").ToArray();
    AssertEq(sizes.Length,3);
    foreach (var size in sizes)
        AssertEq(size.GetFieldRef("Prefix")!.ObjectType,UhdmObjectType.BitSelect);
    const string records="""
        module t;
          struct {integer i; integer a[];} r,s;
          initial begin
            r.i=3;
            r.a=new[4];
            if(r.a.size!=4) $stop;
            s.a.delete;
          end
        endmodule
        """;
    var members=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(records,"member.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(members.TryGetValue(out var store,out var problem),problem?.Message ?? "record");
    var packed=UhdmDatabase.Load(store!.ToPackedBytes());
    var field=packed.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="r.a");
    AssertEq(field.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiDynamicArray);
    AssertTrue(packed.GetFactory(UhdmObjectType.MethodFuncCall).Single(v=>v.Name=="size")
        .GetFieldRef("Prefix")!.GetFieldRef("Actual_group")==field,"field identity");
    var copy=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(records.Replace("r.i=3;","r=s;"),"member.sv")],
        new ElaborationOptions {TopModule="t"});
    AssertTrue(!copy.TryGetValue(out _,out var problem2) && problem2!.Message.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE"),
        "unsupported whole record copy");
    foreach (string bad in new[]{source.Replace("3{","0{"),source.Replace("3{","i{"),
        source.Replace("$right(a[i++])","$right(a[i++],i)")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"rows.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var issue) && issue!.Message.Contains("VFE_"),"invalid row query or count");
    }
});

RunTest("runtime_alias_rows_and_activation_lifetime", () =>
{
    const string source="""
        module t;
          typedef int numbers[$];
          typedef byte bytes[$];
          numbers q[$];
          task automatic check();
            int a[][]='{'{1},'{2,3}};
            q='{{1},numbers'{2,3}};
            q.push_back('{4});
          endtask
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"alias.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "alias");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var q=graph.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="q");
    AssertEq(q.GetFieldList("Variables").Single().GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiQueueArray);
    var a=graph.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="a");
    AssertTrue(a.GetFieldBool("VpiAutomatic"),"activation");
    // An automatic array takes its start value by a statement each time the task runs.
    var start=graph.GetFactory(UhdmObjectType.Assignment).Single(s=>s.GetFieldRef("Lhs")!.GetFieldRef("Actual_group")==a);
    AssertEq(start.GetFieldRef("Rhs")!.GetFieldList("Operands").Count,2);
    var push=graph.GetFactory(UhdmObjectType.MethodTaskCall).Single(v=>v.Name=="push_back");
    AssertEq(push.GetFieldList("Tf_call_args").Single().GetFieldList("Operands").Count,1);
    foreach (var bad in new[]{source.Replace("numbers'{","bytes'{"),source.Replace("numbers q[$]","numbers q[$:2]")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"alias.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var issue) && issue!.Message.Contains("VFE_UNSUPPORTED"),
            "unsupported alias or lifetime");
    }
});

RunTest("module_string_maps_bind_private_tuple_cursors", () =>
{
    const string source="""
        module t;
          string a,b;
          int m[string][string];
          initial begin
            m["a"]["b"]=42;
            foreach (m[a,b]) m[a][b]++;
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"paths.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "tuple");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var map=graph.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="m");
    AssertEq(map.GetFieldList("Attributes").Single(a=>a.Name=="vfe.string_axes.1").GetFieldString("VpiValue"),"2");
    var next=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single(v=>v.Name=="next");
    AssertTrue(next.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")==map,"receiver identity");
    foreach (var arg in next.GetFieldList("Tf_call_args"))
    {
        var key=arg.GetFieldRef("Actual_group")!;
        AssertEq(key.ObjectType,UhdmObjectType.StringVar);
        AssertEq(key.Parent!.ObjectType,UhdmObjectType.ForStmt);
    }
    // A selected fixed row must not acquire a synthetic size() call.
    var fixedRow=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(
        "module t; int a[][5:3]; int n; initial foreach(a[0][j]) n+=j; endmodule")],
        new ElaborationOptions {TopModule="t"});
    AssertTrue(fixedRow.TryGetValue(out var rows,out var problem),problem?.Message ?? "row");
    var loop=UhdmDatabase.Load(rows!.ToPackedBytes()).GetFactory(UhdmObjectType.ForStmt).Single();
    AssertEq(loop.GetFieldRef("VpiCondition")!.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiNeqOp);
    AssertEq(loop.GetFieldRef("VpiForIncStmt")!.GetFieldRef("Rhs")!.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiSubOp);
    foreach (var bad in new[]{"m[a]","m[a][1]","m[a][b][a]"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("m[a][b]",bad),"paths.sv")],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED"),
            "invalid tuple "+bad);
    }
});

RunTest("nested_sequence_declarations_bind_keys_and_initializers", () =>
{
    const string source="""
        module t;
          int fixed_outer[3][$];
          int indexed[int][$];
          int values[][$]='{'{1},'{2,3}};
          int empty[$][2]='{};
          int dyn[2][];
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"nested.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "nested");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    UhdmNode Get(string name)=>graph.GetFactory(UhdmObjectType.ArrayVar).Single(a=>a.Name==name);
    AssertEq(Get("fixed_outer").GetFieldList("Ranges").Single().GetFieldRef("Right_expr")!.GetFieldString("VpiValue"),"UINT:2");
    AssertEq(Get("indexed").GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiAssocArray);
    AssertEq(Get("indexed").GetFieldList("Variables").Single().GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiQueueArray);
    AssertEq(Get("dyn").GetFieldList("Variables").Single().GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiDynamicArray);
    AssertEq(Get("empty").GetFieldRef("Expr")!.GetFieldList("Operands").Count,0);
    var rows=Get("values").GetFieldRef("Expr")!.GetFieldList("Operands");
    AssertEq(rows.Count,2);
    AssertEq(rows[0].GetFieldList("Operands").Count,1);
    AssertEq(rows[1].GetFieldList("Operands").Count,2);
    foreach (string axis in new[]{"[3][$:2]","[missing][$]"})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("[3][$]",axis),"nested.sv")],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var issue) && issue!.Message.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE nested.sv:2"),
            "accepted or mislocated shape "+axis);
    }
});

RunTest("runtime_queries_do_not_fold_to_element_bounds", () =>
{
    const string source="""
        module t;
          int q[$:7];
          int v;
          initial begin
            v=$size(q);
            v=$right(q);
            v=$high(q,1);
            v=$left(q);
            v=$increment(q);
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"query.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "query");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var sizes=graph.GetFactory(UhdmObjectType.MethodFuncCall).Where(c=>c.Name=="size").ToArray();
    AssertEq(sizes.Length,3);
    foreach (var size in sizes)
        AssertEq(size.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")!.Name,"q");
    var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("$high(q,1)","$high(q,v)"),"query.sv")],
        new ElaborationOptions {TopModule="t"});
    AssertTrue(!bad.TryGetValue(out _,out var issue) && issue!.Message.Contains("VFE_SEQUENCE_QUERY query.sv:7"),
        "a variable dimension cannot default to the first axis");
});

RunTest("runtime_outer_retains_row_direction", () =>
{
    const string source="""
        module t;
          byte dyn[][3:1];
          initial begin
            int q[$][$];
            q[0][0]=3;
            dyn=new[1];
            dyn[0]='{4,5,6};
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"rows.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "rows");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var outer=graph.GetFactory(UhdmObjectType.ArrayVar).Single(a=>a.Name=="dyn");
    AssertEq(outer.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiDynamicArray);
    var fixedRow=outer.GetFieldList("Variables").Single();
    AssertEq(fixedRow.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiStaticArray);
    var range=fixedRow.GetFieldList("Ranges").Single();
    AssertEq(range.GetFieldRef("Left_expr")!.GetFieldString("VpiValue"),"UINT:3");
    AssertEq(range.GetFieldRef("Right_expr")!.GetFieldString("VpiValue"),"UINT:1");
    var q=graph.GetFactory(UhdmObjectType.ArrayVar).Single(a=>a.Name=="q");
    AssertEq(q.GetFieldList("Variables").Single().GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiQueueArray);
    foreach (string axis in new[]{"[missing:0]","[$:3]"})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("[3:1]",axis),"rows.sv")],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var issue) && issue!.Message.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE rows.sv:2"),
            "accepted or mislocated row "+axis);
    }
});

RunTest("queue_end_uses_nearest_selector_receiver", () =>
{
    const string source="""
        module t;
          int q[$], p[$], i;
          initial begin
            i=q[p[$]];
            p=q[0:$-1];
            q=q[i:i+1];
            p=q[-1:1];
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"slice.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "queue slices");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var sizes=graph.GetFactory(UhdmObjectType.MethodFuncCall).Where(c=>c.Name=="size").ToArray();
    AssertEq(sizes.Length,2);
    foreach (var (line,name) in new[]{(4,"p"),(5,"q")})
    {
        var call=sizes.Single(c=>c.LineNo==line);
        AssertEq(call.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")!.Name,name);
        AssertEq(call.Parent!.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiSubOp);
    }
    foreach (var range in graph.GetFactory(UhdmObjectType.PartSelect))
        AssertTrue(range.GetFieldBool("VpiConstantSelect")==(range.LineNo==7),"incorrect constant range flag");
    var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText("module t; int i; initial i=i[$]; endmodule","bad.sv")],
        new ElaborationOptions {TopModule="t"});
    AssertTrue(!invalid.TryGetValue(out _,out var issue) && issue!.Message.Contains("VFE_UNBOUND_QUEUE_END bad.sv:1"),
        "wildcard outside a queue cannot become zero");
});

RunTest("packed_enum_preserves_outer_and_element_widths", () =>
{
    const string source="""
        module t;
          enum logic [7:0] {Key=6} [3:2] codes;
          initial codes[2]=Key;
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"packed_enum.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "packed enum");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var variable=graph.GetFactory(UhdmObjectType.LogicVar).Single(v=>v.Name=="codes");
    AssertEq(variable.GetFieldInt("VpiSize"),16L);
    var packed=variable.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
    AssertTrue(packed.ObjectType==UhdmObjectType.PackedArrayTypespec,"packed wrapper");
    AssertEq(packed.GetFieldList("Ranges").Count,1);
    var element=packed.GetFieldRef("Elem_typespec")!.GetFieldRef("Actual_typespec")!;
    AssertTrue(element.ObjectType==UhdmObjectType.EnumTypespec,"lost enum type");
    AssertEq(element.GetFieldList("Enum_consts").Single().GetFieldInt("VpiSize"),8L);
    AssertEq(graph.GetFactory(UhdmObjectType.PartSelect).Single().GetFieldRef("Left_range")!.GetFieldString("VpiValue"),"UINT:7");
    foreach (string axis in new[]{"[missing:0]","[8192:0]"})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("[3:2]",axis),"packed_enum.sv")],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var issue) && issue!.Message.Contains("VFE_UNSUPPORTED_PACKED_ENUM packed_enum.sv:2"),
            "accepted or mislocated packed axis "+axis);
    }
});

RunTest("module_enum_depends_on_prior_parameters", () =>
{
    const string source="""
        module t #(parameter int SHIFT=2);
          localparam logic [7:0] A=(1<<SHIFT), B=(A<<1);
          typedef enum logic [7:0] {Zero='0, Low=A, Both=A|B, Next} flags_t;
          localparam flags_t DEFAULT_VALUE=Both;
          typedef enum int {FromType=DEFAULT_VALUE+5, Successor} counter_t;
          typedef enum logic [3:0] {Packed={2'b01,2'b10}, All='1} packed_t;
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"enum.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "enum labels");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach (var (name,value) in new[]{("Zero",0),("Low",4),("Both",12),("Next",13),("FromType",17),("Successor",18),("Packed",6),("All",15)})
        AssertEq(graph.GetFactory(UhdmObjectType.EnumConst).Single(n=>n.Name==name).GetFieldString("VpiValue"),"UINT:"+value);
    var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("Both=A|B","Both=A|missing"),"enum.sv")],
        new ElaborationOptions {TopModule="t"});
    AssertTrue(!bad.TryGetValue(out _,out var issue) && issue!.Message.Contains("VFE_UNRESOLVED_ENUM_VALUE enum.sv:3 Both"),
        "unresolved enum label must retain its diagnostic");
});

RunTest("bounded_queue_preserves_inclusive_maximum", () =>
{
    const string source="""
        module t;
          localparam int N=2;
          int variable;
          int a[$:N-1];
          int b[$:0];
          int c[$];
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"bounds.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "queue");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach (var (name,maximum) in new[]{("a",1),("b",0),("c",-1)})
    {
        var queue=graph.GetFactory(UhdmObjectType.ArrayVar).Single(q=>q.Name==name);
        AssertEq(queue.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiQueueArray);
        var ranges=queue.GetFieldList("Ranges");
        AssertEq(ranges.Count,maximum<0 ? 0 : 1);
        if (maximum<0) continue;
        AssertEq(ranges.Single().GetFieldRef("Left_expr")!.GetFieldString("VpiValue"),"UINT:0");
        AssertEq(ranges.Single().GetFieldRef("Right_expr")!.GetFieldString("VpiValue"),"UINT:"+maximum);
    }
    foreach (string invalid in new[]{"-1","variable","32'hxxxxxxxx","64'h80000000","'z","5'sh1f"})
    {
        var rejected=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("N-1",invalid),"bounds.sv")],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!rejected.TryGetValue(out _,out var issue) &&
            issue!.Message.Contains("VFE_UNSUPPORTED_QUEUE_BOUND") && issue.Message.Contains("bounds.sv:4"),
            "accepted or mislocated bound "+invalid);
    }
});

RunTest("null_and_discarded_cast_preserve_function_context", () =>
{
    const string source="""
        class Item; endclass
        module t;
          Item obj;
          initial begin
            obj=Item'(null);
            void'($cast(obj,null));
            $cast(obj,null);
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"nullcast.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "null cast");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var calls=graph.GetFactory(UhdmObjectType.SysFuncCall).Where(o=>o.Name=="$cast").ToArray();
    AssertEq(calls.Length,1);
    var task=graph.GetFactory(UhdmObjectType.SysTaskCall).Single(o=>o.Name=="$cast");
    foreach (var call in new[]{calls[0],task})
    {
        var literal=call.GetFieldList("Tf_call_args").Last();
        AssertEq(literal.GetFieldString("VpiDecompile"),"null");
        AssertEq(literal.GetFieldInt("VpiSize"),64L);
        AssertTrue(literal.LineNo>0,"missing null literal location");
    }
    AssertEq(graph.GetFactory(UhdmObjectType.Constant).Count(c=>c.GetFieldString("VpiDecompile")=="null"),3);
});

RunTest("locator_retains_queue_type_and_initial_elements", () =>
{
    const string source="""
        module t;
          int unsigned a[string]='{"a":5};
          int unsigned q[$]='{11,2};
          byte values[]='{7};
          string s;
          initial begin
            s=$typename(a.min);
            s=$typename(q.max());
            s=$typename(values.min);
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"locator.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "locator");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var calls=graph.GetFactory(UhdmObjectType.MethodFuncCall).Where(c=>c.Name is "min" or "max").ToArray();
    AssertEq(calls.Length,3);
    foreach (var call in calls)
    {
        var receiver=call.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")!;
        var queue=call.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
        AssertEq(queue.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiQueueArray);
        var element=receiver.GetFieldList("Variables").Single().GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec");
        AssertTrue(element!=null && element==queue.GetFieldRef("Elem_typespec")!.GetFieldRef("Actual_typespec"),
            "locator returned a different type");
        if (receiver.Name!="a")
            AssertEq(receiver.GetFieldRef("Expr")!.GetFieldList("Operands").Count,receiver.Name=="q" ? 2 : 1);
    }
    var invalid=source.Replace("'{11,2}","'{default:0}");
    var rejected=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(invalid)],new ElaborationOptions {TopModule="t"});
    AssertTrue(!rejected.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_ARRAY_INITIALIZER"),
        "accepted a default without an inferable sequence length");
});

RunTest("cast_target_from_declared_variable", () =>
{
    const string source="""
        module t;
          int x;
          chandle opaque;
          bit signed [12:0] target;
          string msg;
          initial begin
            target=type(target)'(x);
            msg=type(msg)'(x);
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"casts.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "cast");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var handle=graph.GetFactory(UhdmObjectType.ChandleVar).Single();
    AssertEq(handle.Name,"opaque");
    AssertEq(handle.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.ObjectType,UhdmObjectType.ChandleTypespec);
    var casts=graph.GetFactory(UhdmObjectType.Operation).Where(o=>o.GetFieldInt("VpiOpType")==UhdmVpi.VpiCastOp).ToList();
    AssertEq(casts.Count,2);
    var vector=casts.Single(o=>o.GetFieldInt("VpiSize")==13);
    AssertTrue(vector.GetFieldRef("Typespec")!.GetFieldBool("VpiSigned"),"lost signed target");
    AssertEq(casts.Single(o=>o!=vector).GetFieldRef("Typespec")!.ObjectType,UhdmObjectType.StringTypespec);
    {
        var invalid=source.Replace("type(target)","type(notDeclared)");
        var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(invalid)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!check.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_TYPE_REFERENCE"),
            "accepted unresolved expression type notDeclared");
    }
    {
        var exprType=source.Replace("type(target)","type(x+1)");
        var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(exprType)],new ElaborationOptions {TopModule="t"});
        AssertTrue(check.TryGetValue(out _,out var error),error?.Message ?? "type(x+1)");
    }
});

RunTest("generic_interface_specializes_each_instance", () =>
{
    const string source="""
        interface First #(parameter W=1); logic [W-1:0] v; endinterface
        interface Second #(parameter W=2); logic [W-1:0] z; endinterface
        module Leaf(input logic en, interface io);
          localparam int actual=io.W;
        endmodule
        module Relay(interface data); Leaf leaf(1'b1,data); endmodule
        module t;
          First #(7) x(); Second #(13) y();
          Relay a(.data(x)); Relay b(y);
        endmodule
        """;
    var r=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"generic.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(r.TryGetValue(out var db,out var why),why?.Message ?? "generic");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var values=graph.GetFactory(UhdmObjectType.Parameter).Where(v=>v.Name=="actual").Select(v=>v.GetFieldString("VpiValue"));
    AssertEq(string.Join(",",values),"INT:7,INT:13");
    foreach (var (name,bits) in new[]{("io.v",7),("io.z",13)})
    {
        var port=graph.GetFactory(UhdmObjectType.Port).Single(p=>p.Name==name);
        AssertEq(port.GetFieldRef("Low_conn")!.GetFieldRef("Actual_group")!.GetFieldInt("VpiSize"),(long)bits);
        AssertEq(port.GetFieldRef("High_conn")!.GetFieldString("VpiFullName"),"data."+name[3..]);
    }
    foreach (var stmt in new[]{"p.drive();","p.sample(1);","p.hidden();","n=p.drive(1);"})
    {
        string bad=$"interface Bus; int v; task drive(input int n); v=n; endtask function int sample(); return v; endfunction task hidden(); endtask modport mp(import drive, import sample); endinterface module sink(interface p); int n; initial {stmt} endmodule module hop(interface.mp p); sink s(p); endmodule module t; Bus b(); hop h(b); endmodule";
        var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"call.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!check.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_INTERFACE_CALL"),"accepted "+stmt);
    }
    foreach (var (view,stmt,actual,code) in new[]{
        ("mp","initial p.v=1;","b","VFE_MODPORT_INPUT_WRITE"),
        ("mp","assign p.v=1;","b","VFE_MODPORT_INPUT_WRITE"),
        ("absent","","b","VFE_GENERIC_INTERFACE"),
        ("mp","","n","VFE_GENERIC_INTERFACE")})
    {
        string bad=$"interface Bus; int v; modport mp(input v); endinterface module use_it(interface.{view} p); {stmt} endmodule module t; int n; Bus b(); use_it u({actual}); endmodule";
        var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"bad.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!check.TryGetValue(out _,out var err) && err!.Message.Contains(code),"accepted "+bad);
    }
});

RunTest("method_projection_binds_values_and_indices_to_each_call", () =>
{
    const string source="""
        module t;
          int a[], outq[$], limit, x;
          initial begin
            a.sort with (item < limit);
            outq=a.find_index(x) with (x.index == x);
          end
        endmodule
        """;
    var r=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"projection.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(r.TryGetValue(out var db,out var why),why?.Message ?? "projection");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var sort=graph.GetFactory(UhdmObjectType.MethodTaskCall).Single(v=>v.Name=="sort");
    var find=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single(v=>v.Name=="find_index");
    foreach (var call in new[]{sort,find})
    {
        AssertEq(call.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")!.Name,"a");
        AssertEq(call.GetFieldList("Tf_call_args").Count,0);
        var args=call.GetFieldRef("With")!.GetFieldList("Operands");
        var left=args[0].GetFieldRef("Actual_group")!;
        var right=args[1].GetFieldRef("Actual_group")!;
        AssertEq(left.Name,call==sort ? "item" : "x.index");
        AssertEq(right.Name,call==sort ? "limit" : "x");
        AssertTrue(left.Parent==call && left.GetFieldBool("VpiAutomatic"),"wrong iterator owner");
        AssertEq(right.Parent==call,call==find);
    }
    foreach (var invalid in new[]{"a.sort(x,y) with (x)","a.sort with (item++)"})
    {
        var bad=source.Replace("a.sort with (item < limit)",invalid);
        var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"bad.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!check.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_UNSUPPORTED_ARRAY_METHOD"),"ignored "+invalid);
    }
});

RunTest("fixed_initializer_tracks_each_declared_direction", () =>
{
    const string source="""
        module t;
          int cells[3:2][5:6]='{'{1,2},'{3,4}};
          int single[1]={9};
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"init.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var err),err?.Message ?? "fixed");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var arrays=graph.GetFactory(UhdmObjectType.ArrayVar).ToDictionary(v=>v.Name);
    var init=arrays["cells"].GetFieldRef("Expr");
    AssertTrue(init!=null,"lost declaration initializer");
    var values=init!.GetFieldList("Operands");
    AssertEq(values.Count,4);
    AssertEq(string.Join(",",values.Select(v=>v.GetFieldString("VpiValue"))),"INT:1,INT:2,INT:3,INT:4");
    AssertEq(arrays["single"].GetFieldRef("Expr")!.GetFieldList("Operands").Count,1);
    foreach (var bad in new[]{source.Replace("1,2","1"),source.Replace("3,4","3,4,5"),
        source.Replace("'{1,2},'{3,4}","1,2,3,4")})
    {
        var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"bad.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!check.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED_ARRAY_INITIALIZER"),"wrong extent");
    }
});

RunTest("map_alias_default_is_not_an_entry", () =>
{
    const string source="""
        module t;
          initial begin
            typedef bit [3:0] nibble_t;
            typedef string dict_t[nibble_t];
            dict_t a;
            a='{default:"missing", 4'd3:"present"};
            a='{};
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"alias.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var err),err?.Message ?? "alias");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var array=graph.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="a");
    AssertEq(array.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiAssocArray);
    var patterns=graph.GetFactory(UhdmObjectType.Operation)
        .Where(v=>v.GetFieldInt("VpiOpType")==UhdmVpi.VpiAssignmentPatternOp).ToArray();
    AssertEq(patterns.Length,2);
    var operands=patterns.Single(v=>v.GetFieldList("Operands").Count>0).GetFieldList("Operands");
    AssertEq(operands.Count,3);
    AssertEq(operands[2].ObjectType,UhdmObjectType.TaggedPattern);
    AssertEq(operands[2].Name,"default");
    AssertEq(operands[2].GetFieldRef("Pattern")!.GetFieldString("VpiValue"),"STRING:missing");
    foreach (var bad in new[]{source.Replace("4'd3","default"),source.Replace("4'd3","3:\"other\",19")})
    {
        var check=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad,"bad.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!check.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED_MAP_PATTERN"),"duplicate alias key");
    }
});

RunTest("typed_map_retains_handle_and_tuple_identity", () =>
{
    const string source="""
        class Key; int id; endclass
        module t;
          int m[Key];
          logic [31:0] grid[logic [31:0]][logic [63:0]];
          initial grid[5][8]=9;
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"map.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var err),err?.Message ?? "typed map");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var maps=graph.GetFactory(UhdmObjectType.ArrayVar).ToDictionary(m=>m.Name);
    AssertEq(maps["m"].GetFieldString("VpiDecompile"),"class");
    var ts=maps["m"].GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
    var key=ts.GetFieldRef("Index_typespec")!.GetFieldRef("Actual_typespec")!;
    AssertEq(key.ObjectType,UhdmObjectType.ClassTypespec);
    AssertTrue(key.GetFieldRef("Class_defn")==graph.GetFactory(UhdmObjectType.ClassDefn).Single(),"lost handle declaration");
    AssertEq(maps["grid"].GetFieldList("Attributes").Single(a=>a.Name=="vfe.paired_key.1").GetFieldString("VpiValue"),"32,64");
    var access=graph.GetFactory(UhdmObjectType.BitSelect).Single(v=>v.Name=="grid");
    AssertEq(access.GetFieldRef("VpiIndex")!.GetFieldInt("VpiSize"),96L);
    foreach (var malformed in new[]{source.Replace("[Key]","[Missing]"),source.Replace("[5][8]","[5]"),
        source.Replace("[5][8]","[5][4'bxx01]")})
    {
        var rejected=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(malformed,"bad.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!rejected.TryGetValue(out _,out var reason) && reason!.Message.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE"),"bad typed key");
    }
});

RunTest("receiver_window_binds_each_signed_endpoint", () =>
{
    const string source="""
        class Window;
          rand int value;
          int low, high;
          constraint bounds { value > low - 1; value <= high + 2; }
        endclass
        module t; Window w; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"window.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var err),err?.Message ?? "bounds");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var owner=graph.GetFactory(UhdmObjectType.ClassDefn).Single();
    var terms=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items");
    AssertEq(terms.Count,2);
    foreach (var (i,cmp,op,name) in new[]{(0,UhdmVpi.VpiGtOp,UhdmVpi.VpiSubOp,"low"),
        (1,UhdmVpi.VpiLeOp,UhdmVpi.VpiAddOp,"high")})
    {
        AssertEq(terms[i].GetFieldInt("VpiOpType"),(long)cmp);
        var endpoint=terms[i].GetFieldList("Operands")[1];
        AssertEq(endpoint.GetFieldInt("VpiOpType"),(long)op);
        var args=endpoint.GetFieldList("Operands");
        AssertTrue(args[0].GetFieldRef("Actual_group")==owner.GetFieldList("Variables").Single(v=>v.Name==name),"wrong state field");
        AssertEq(args[1].GetFieldString("VpiValue"),"INT:"+(i+1));
    }
    foreach (var (before,after) in new[]{("int low","int unsigned low"),("low - 1","value - 1"),("high + 2","high + low")})
        AssertGeneral(source.Replace(before,after),after);
    foreach (var invalid in new[]{source.Replace("low - 1","missing - 1"),source.Replace("high + 2","high++")})
    {
        var rejected=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(invalid,"bad.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!rejected.TryGetValue(out _,out var reason) && reason!.Message.Contains("VFE_UNSUPPORTED"),"invalid window");
    }
});

RunTest("ragged_row_and_state_offset_constraints_keep_both_operands", () =>
{
    const string source="""
        class Bag;
          rand int rows[][];
          rand int x;
          int st;
          constraint shape { rows.size < 20; rows[1].size < 10; rows[3].size() == 2; }
          constraint bound { x < st + 2; }
        endclass
        module t; Bag obj; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"rows.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "rows");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var rules=graph.GetFactory(UhdmObjectType.Constraint).ToDictionary(c=>c.Name);
    var terms=rules["shape"].GetFieldList("Constraint_items");
    AssertEq(terms.Count,3);
    foreach (var (slot,index,bound) in new[]{(1,1,10),(2,3,2)})
    {
        var pair=terms[slot].GetFieldList("Operands");
        AssertEq(pair[0].Name,"vfe.array.row_size");
        var args=pair[0].GetFieldList("Tf_call_args");
        AssertEq(args[0].Name,"rows");
        AssertEq(args[1].GetFieldString("VpiValue"),"INT:"+index);
        AssertEq(pair[1].GetFieldString("VpiValue"),"INT:"+bound);
    }
    var order=rules["bound"];
    AssertEq(order.GetFieldList("Attributes").Single().Name,"vfe.field_order.3");
    var sum=order.GetFieldList("Constraint_items").Single().GetFieldList("Operands")[1];
    AssertEq(sum.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiAddOp);
    AssertEq(sum.GetFieldList("Operands")[0].GetFieldRef("Actual_group")!.Name,"st");
    AssertEq(sum.GetFieldList("Operands")[1].GetFieldString("VpiValue"),"INT:2");
    foreach (var invalid in new[]{source.Replace("size()","size(7)"),source.Replace("rows[1]","rows[missing]")})
    {
        var rejected=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(invalid,"bad.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!rejected.TryGetValue(out _,out var reason) && reason!.Message.Contains("VFE_UNSUPPORTED"),"invalid row or state");
    }
    AssertGeneral(source.Replace("int st;","rand int st;"));
});

RunTest("wildcard_class_array_has_no_fabricated_index_type", () =>
{
    const string source="""
        class Bag;
          rand int a[*];
          rand int b[int];
        endclass
        module t;
          Bag obj;
          initial begin obj=new; obj.a[64'h1000000ff]=2; obj.a[8'shff]=3; if (!obj.randomize(null)) $stop; end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"bag.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "wildcard");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var fields=graph.GetFactory(UhdmObjectType.ClassDefn).Single().GetFieldList("Variables");
    foreach(var field in fields)
    {
        AssertEq(field.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiAssocArray);
        var ts=field.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
        AssertEq(ts.GetFieldRef("Elem_typespec")!.GetFieldRef("Actual_typespec")!.ObjectType,UhdmObjectType.IntTypespec);
        AssertEq(field.Name=="a",ts.GetFieldRef("Index_typespec")==null);
        AssertEq(field.GetFieldString("VpiDecompile"),field.Name=="a" ? "wildcard" : "int");
    }
    AssertEq(fields.Count,2);
    var indices=graph.GetFactory(UhdmObjectType.BitSelect).Select(s=>s.GetFieldRef("VpiIndex")!).ToArray();
    AssertEq(indices.Length,2);
    AssertEq(indices[0].GetFieldInt("VpiSize"),64L);
    AssertEq(indices[1].GetFieldInt("VpiSize"),8L);
    foreach (var invalid in new[]{
        source.Replace("a[*]","a[*][*]"),
        source.Replace("int a[*]","string a[*]"),
        source.Replace("if (!obj.randomize(null)) $stop;","foreach (obj.a[i]) $display(i);")})
    {
        var rejected=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(invalid,"bad.sv")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!rejected.TryGetValue(out _,out var reason) && reason!.Message.Contains("VFE_UNSUPPORTED"),"invalid wildcard");
    }
});

RunTest("keyed_class_projection_preserves_bindings_without_mutating_plain_graph", () =>
{
    const string source="""
        class PrivateWord;
          rand bit [7:0] private_data;
          constraint low_marker { private_data > 125; }
          constraint high_marker { private_data < 20; }
        endclass
        module t;
          PrivateWord item;
          initial begin item=new(); if (item.randomize()) $stop; $display("literal"); $finish; end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source,"sample.sv")],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "projection");
    var plain=db!.ToPackedBytes();
    var bytes=db.ToIdentifierProtectedBytes("demo-key");
    AssertTrue(bytes.SequenceEqual(db.ToIdentifierProtectedBytes("demo-key")),"unstable export");
    AssertTrue(!bytes.SequenceEqual(db.ToIdentifierProtectedBytes("another-key")),"key not applied");
    AssertTrue(plain.SequenceEqual(db.ToPackedBytes()),"plain graph changed");
    var graph=UhdmDatabase.Load(bytes);
    var word=graph.GetFactory(UhdmObjectType.ClassDefn).Single();
    AssertEq(word.Name,"PSSemY");
    AssertEq(word.File,"PSMWeY");
    var variable=word.GetFieldList("Variables").Single();
    AssertEq(variable.Name,"PSB8dc");
    AssertEq(variable.FullName,word.Name+"."+variable.Name);
    foreach (var clause in graph.GetFactory(UhdmObjectType.Constraint))
    {
        AssertEq(clause.GetFieldList("Attributes").Single().GetFieldString("VpiValue"),"vfe.redacted.1");
        var lhs=clause.GetFieldList("Constraint_items").Single().GetFieldList("Operands")[0];
        AssertEq(lhs.Name,variable.Name);
    }
    AssertTrue(graph.GetFactory(UhdmObjectType.Constant).Any(c=>c.GetFieldString("VpiValue")=="STRING:literal"),"literal changed");
    var colliding=new UhdmDatabase();
    foreach (string name in new[]{"row4118","row6084","row4118"})
        colliding.Create(UhdmObjectType.RefObj).SetString("VpiName",name);
    var ids=UhdmDatabase.Load(colliding.ToIdentifierProtectedBytes("demo-key")).GetFactory(UhdmObjectType.RefObj);
    AssertEq(string.Join(",",ids.Select(n=>n.Name)),"PS8tXt,PS8tXt97l,PS8tXt");
    bool invalid=false;
    try { db.ToIdentifierProtectedBytes(" "); }
    catch (ArgumentException) { invalid=true; }
    AssertTrue(invalid,"blank key");
    foreach (var (kind,field,value) in new[]{
        (UhdmObjectType.Constant,"VpiValue","STRING:%m"),
        (UhdmObjectType.Constant,"VpiDecompile","%m")})
    {
        var other=new UhdmDatabase();
        other.Create(kind).SetString(field,value);
        invalid=false;
        try { other.ToIdentifierProtectedBytes("demo-key"); }
        catch (InvalidDataException) { invalid=true; }
        AssertTrue(invalid,"unsupported payload escaped");
    }
});

RunTest("record_column_constructors_and_sparse_owners_survive_reload", () =>
{
    const string source="""
        class C;
          typedef struct { rand int keys[string]; rand int queue[$]; bit flag; } row_t;
          typedef struct { rand int data[3]; bit flag; } entry_t;
          rand row_t rows[3];
          rand entry_t fifo[$], buffer[];
          constraint c { foreach(rows[i]) { rows[i].keys["a"] inside {7}; } }
          function new();
            buffer=new[2];
            fifo.push_back('{data:'{3,2,1},flag:1});
            foreach(rows[i]) begin
              rows[i].keys='{"a":0};
              rows[i].keys["a"]=i;
              rows[i].queue={4,5};
              if (!rows[i].keys.exists("a") || rows[i].keys["a"]!=i) $stop;
            end
          endfunction
        endclass
        module t; C inst; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "constructors");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var rows=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items")
        .Select(op=>op.GetFieldList("Operands")[0].GetFieldList("Tf_call_args")[0].GetFieldRef("Actual_group")!.Name);
    AssertEq(string.Join(",",rows),"rows[0].keys,rows[1].keys,rows[2].keys");
    var pushes=graph.GetFactory(UhdmObjectType.MethodTaskCall).Where(c=>c.Name=="push_back")
        .Select(c=>c.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")!.Name);
    AssertEq(string.Join(",",pushes),"fifo.data,fifo.flag");
    AssertEq(graph.GetFactory(UhdmObjectType.FuncCall).Count(c=>c.Name=="__new_array__"),2);
    AssertEq(graph.GetFactory(UhdmObjectType.MethodFuncCall).Count(c=>c.Name=="exists"),3);
    foreach (var invalid in new[]{source.Replace("rows[i].keys[\"a\"]=i","rows[i++].keys[\"a\"]=i"),
        source.Replace(",flag:1",""),source.Replace("buffer=new[2]","buffer[0]=1")})
    {
        var rejected=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(invalid)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!rejected.TryGetValue(out _,out _),"malformed or unsupported record update accepted");
    }
});

RunTest("record_columns_preserve_member_and_outer_axis_identity", () =>
{
    const string source="""
        class C;
          typedef struct { rand int row[3]; rand int id; bit keep; } rec_t;
          rand rec_t data[string], other[string];
          constraint c {
            foreach(data[i]) foreach(data[i].row[j]) data[i].row[j] inside {[17:45]};
            foreach(other[i]) other[i].id inside {9,15};
          }
        endclass
        module t; C inst; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "columns");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var block=graph.GetFactory(UhdmObjectType.Constraint).Single();
    var fields=block.GetFieldList("Constraint_items").Select(op=>op.GetFieldList("Operands")[0]
        .GetFieldList("Tf_call_args").Single().GetFieldRef("Actual_group")!).ToArray();
    AssertEq(fields[0].Name,"data.row");
    AssertEq(fields[1].Name,"other.id");
    AssertEq(fields[0].GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiAssocArray);
    AssertEq(fields[0].GetFieldList("Variables").Single().GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiStaticArray);
    AssertTrue(!fields[0].Parent!.GetFieldList("Variables").Single(f=>f.Name=="data.keep").GetFieldBool("VpiIsRandomized"),
        "non-rand member must retain state");
    foreach (var bad in new[]{"data[i].row[k]","data[k].row[j]","data[i].missing"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("data[i].row[j] inside",bad+" inside"))],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED"),
            "wrong binding "+bad);
    }
});

RunTest("declared_member_loop_binds_size_and_projection_to_one_sequence", () =>
{
    const string source="""
        class Child; rand int number; endclass
        class C;
          rand Child elems[];
          constraint c { foreach (elems[i]) elems[i].number<7; elems.size()==2; }
        endclass
        module t; C inst; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "handle loop");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var block=graph.GetFactory(UhdmObjectType.Constraint).Single();
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.handle_members.1");
    var items=block.GetFieldList("Constraint_items");
    var array=items[0].GetFieldRef("Variable")!.GetFieldRef("Actual_group");
    AssertTrue(ReferenceEquals(array,items[1].GetFieldList("Operands")[0].GetFieldList("Tf_call_args").Single().GetFieldRef("Actual_group")),
        "size and loop share storage");
    var target=items[0].GetFieldList("Constraint_exprs").Single().GetFieldList("Operands")[0].GetFieldRef("Actual_group");
    AssertEq(target!.Name,"number");
    AssertEq(target.Parent!.Name,"Child");
    foreach (var bad in new[]{"elems[j].number","elems[i].missing"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("elems[i].number",bad))],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT"),
            "unbound member or index");
    }
});

RunTest("word_predicates_preserve_signed_exponents_and_both_branches", () =>
{
    const string source="""
        class C;
          rand int v;
          rand bit flag;
          constraint c { v**4'shf==0; v**4'hf!=0; }
          constraint d { if (flag) v>0; else v<0; }
        endclass
        module t; C inst; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "predicate");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var terms=graph.GetFactory(UhdmObjectType.Constraint).ToArray();
    AssertEq(terms.Length,2);
    AssertTrue(terms.All(t=>t.GetFieldList("Attributes").Single().Name=="vfe.word_predicates.1"),"one representation");
    var branch=graph.GetFactory(UhdmObjectType.ConstrIfElse).Single();
    AssertEq(branch.GetFieldList("Constraint_exprs").Count,1);
    AssertEq(branch.GetFieldList("Else_constraint_exprs").Count,1);
    var powers=terms.Single(t=>t.Name=="c").GetFieldList("Constraint_items").Select(t=>t.GetFieldList("Operands")[0]).ToArray();
    AssertTrue(powers.All(t=>t.GetFieldInt("VpiOpType")==UhdmVpi.VpiPowerOp),"powers");
    AssertEq(powers.Length,2);
    var exponents=powers.Select(p=>p.GetFieldList("Operands")[1]).ToArray();
    AssertTrue(exponents.All(e=>e.GetFieldInt("VpiSize")==4 && e.GetFieldString("VpiValue")=="HEX:f"),"same raw bits");
    AssertTrue(exponents[0].GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldBool("VpiSigned"),"signed");
    AssertTrue(exponents[1].GetFieldRef("Typespec")==null,"unsigned");
    foreach (var bad in new[]{"v==$urandom()", "v==4'hx"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("v>0",bad))],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT"),
            "unsupported companion");
    }
    AssertGeneral(source.Replace("v>0","soft v>0"));
});

RunTest("associative_string_path_keeps_distinct_cursors", () =>
{
    const string source="""
        class C;
          rand int m[string][string][string];
          function void fill();
            m[""]["ab"]["c"]=1;
            foreach (m[a,b,c]) m[a][b][c]++;
          endfunction
        endclass
        module t; C inst; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "string map");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var map=graph.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="m");
    AssertEq(map.GetFieldList("Attributes").Single(a=>a.Name=="vfe.string_axes.1").GetFieldString("VpiValue"),"3");
    var cursors=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single(c=>c.Name=="next")
        .GetFieldList("Tf_call_args").Select(a=>a.GetFieldRef("Actual_group")).ToArray();
    AssertEq(cursors.Length,3);
    var paths=graph.GetFactory(UhdmObjectType.FuncCall).Where(c=>c.Name=="__vfe_string_path__").ToArray();
    AssertTrue(paths.Any(p=>p.GetFieldList("Tf_call_args").Select(a=>a.GetFieldRef("Actual_group")).SequenceEqual(cursors)),
        "same cursor order after reload");
    foreach (string bad in new[]{source.Replace("m[a][b][c]","m[a][b]"),source.Replace("m[a,b,c]","m[a,b,b]"),
                                source.Replace("m[a][b][c]","m[a][3][c]")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED"),
            "invalid tuple must fail");
    }
});

RunTest("solve_before_keeps_ordered_record_and_index_identity", () =>
{
    const string source="""
        typedef struct { rand bit left; rand bit right; } Word;
        class C;
          rand Word words[3];
          rand bit mode;
          constraint c {
            foreach (words[i]) {
              solve mode before words[i].left, words[i].right;
              solve words[i].left before words[i].right;
            }
          }
        endclass
        module t; C c; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "ordered elements");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var loop=graph.GetFactory(UhdmObjectType.ConstrForeach).Single();
    var binder=loop.GetFieldList("VpiLoopVars").Single();
    var array=loop.GetFieldRef("Variable")!.GetFieldRef("Actual_group")!;
    var edges=loop.GetFieldList("Constraint_exprs");
    AssertEq(edges.Count,2);
    var after=edges[0].GetFieldList("Solve_afters");
    AssertEq(after.Count,2);
    var selected=after[1].GetFieldList("Path_elems");
    AssertTrue(ReferenceEquals(selected[0].GetFieldRef("Actual_group"),array),"same array");
    AssertTrue(ReferenceEquals(selected[0].GetFieldRef("VpiIndex")!.GetFieldRef("Actual_group"),binder),"bound loop variable");
    AssertEq(selected[1].GetFieldRef("Actual_group")!.Name,"right");
    var before=edges[1].GetFieldList("Solve_befores").Single().GetFieldList("Path_elems");
    AssertEq(before[1].GetFieldRef("Actual_group")!.Name,"left");
});

RunTest("guard_tree_keeps_both_arms_and_conditional_soft_disable", () =>
{
    const string source="""
        class Gate;
          rand bit [3:0] mode,a,b;
          constraint cases {
            (mode==4'd1) -> if (a==4'd2) b==4'd7; else b==4'd8;
          }
        endclass
        class State;
          bit toggle;
          rand bit [3:0] value;
          constraint pref { soft value==4'd7; }
          constraint override_c { (toggle==1'b1) -> disable soft value; }
        endclass
        module t; Gate g; State s; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "guarded constraints");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var branch=graph.GetFactory(UhdmObjectType.ConstrIfElse).Single();
    foreach (string key in new[]{"Constraint_exprs","Else_constraint_exprs"})
    {
        var op=branch.GetFieldList(key).Single().GetFieldList("Constraint_items").Single();
        var args=op.GetFieldList("Operands");
        AssertEq(args[0].GetFieldRef("Actual_group")!.Name,"b");
        AssertEq(args[1].GetFieldString("VpiValue"),key=="Constraint_exprs"?"UINT:7":"UINT:8");
    }
    var disable=graph.GetFactory(UhdmObjectType.SoftDisable).Single();
    AssertEq(disable.GetFieldRef("Expr")!.Name,"value");
    var guard=disable.Parent!.GetFieldRef("Condition")!;
    AssertEq(guard.GetFieldList("Operands")[0].GetFieldRef("Actual_group")!.Name,"toggle");
});

RunTest("mixed_row_constraints_preserve_rank_and_index_coefficients", () =>
{
    const string source="""
        class Matrix;
          rand int q[$][];
          rand int r[3][$];
          constraint affine { foreach(q[i,j]) q[i][j] == 3*i + j*2 + 1; }
          constraint point { r[2][0] inside {5,7}; }
          function new(); q={}; r[2]={4}; endfunction
          function void check(); foreach(q[i,j]) $display("%d",q[i][j]); endfunction
        endclass
        module t; Matrix m; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "row domains");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single();
    var rules=cls.GetFieldList("Constraints");
    AssertEq(rules.Count,2);
    for (int i=0;i<rules.Count;++i)
    {
        var op=rules[i].GetFieldList("Constraint_items").Single();
        var args=op.GetFieldList("Operands");
        var target=cls.GetFieldList("Variables").Single(v=>v.Name==(i==0?"q":"r"));
        AssertTrue(ReferenceEquals(target,args[0].GetFieldRef("Actual_group")),"row storage");
        AssertEq(string.Join(",",args.Skip(1).Select(v=>v.GetFieldString("VpiValue"))),
            i==0?"INT:2,INT:3,INT:2,INT:1":"INT:0,INT:2,INT:0,INT:5,INT:7");
    }
    AssertTrue(graph.GetFactory(UhdmObjectType.FuncCall).Any(n=>n.Name=="__empty_queue__"),"explicit empty sequence");
});

RunTest("packed_constraints_bind_later_properties_and_enum_declarations", () =>
{
    const string source="""
        typedef enum bit [7:0] { Idle=3, Busy=7, Error=12 } State;
        class Packet;
          constraint valid { state inside {Idle,Busy}; }
          constraint payload { code inside {1,4} || code inside {4,8}; id > 0; }
          rand State state;
          rand logic [47:0] code;
          rand logic [79:0] id;
        endclass
        module t; Packet p; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "forward declarations");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single();
    var rules=cls.GetFieldList("Constraints");
    AssertEq(rules.Count,2);
    AssertEq(rules[0].Name,"valid");
    var member=rules[0].GetFieldList("Constraint_items").Single().GetFieldList("Operands");
    var state=cls.GetFieldList("Variables").Single(f=>f.Name=="state");
    AssertTrue(ReferenceEquals(state,member[0].GetFieldRef("Actual_group")),"enum storage");
    var labels=state.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldList("Enum_consts");
    AssertTrue(ReferenceEquals(labels.Single(v=>v.Name=="Busy"),member[2].GetFieldRef("Actual_group")),"enum label");
    var union=rules[1].GetFieldList("Constraint_items")[0];
    AssertEq(union.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiInsideOp);
    AssertEq(union.GetFieldList("Operands").Count,5);
});

RunTest("projected_reduction_limit_tracks_declared_extent", () =>
{
    const string source="""
        class Packet;
          rand int data[9:6];
          constraint bound { data.sum() with (item) < 1000; }
        endclass
        module t; Packet p; endmodule
        """;
    var trees=new[] { SyntaxTree.FromText(source) };
    // The limit is an elaboration policy, not an array declaration cap.
    var options=new ElaborationOptions { TopModule="t",ConstraintArrayLimit=3 };
    var rejected=UhdmElaborator.ElaborateResult(trees,options);
    AssertTrue(!rejected.TryGetValue(out _,out var err) && err!.Message.Contains("VFE_CONSTRAINT_ARRAY_LIMIT"),
        "oversized reduction was accepted or misreported");
    options=options with { ConstraintArrayLimit=4 };
    var legal=UhdmElaborator.ElaborateResult(trees,options);
    AssertTrue(legal.TryGetValue(out _,out var error),error?.Message ?? "boundary");
});

RunTest("grid_retains_guarded_axis_and_procedural_iteration", () =>
{
    const string source="""
        class Matrix;
          rand bit [3:0] data[2][2];
          constraint shape {
            foreach(data[i,j]) {
              data[i][j]<=4'd8;
              if (j>0) data[i][j]>data[i][j-1];
            }
          }
          function void check();
            foreach(data[i,j]) $display("%d",data[i][j]);
          endfunction
        endclass
        module t; Matrix m; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "grid");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var loop=graph.GetFactory(UhdmObjectType.ConstrForeach).Single();
    AssertEq(loop.GetFieldRef("Variable")!.GetFieldRef("Actual_group")!.Name,"data");
    var axes=loop.GetFieldList("VpiLoopVars");
    AssertEq(axes.Count,2);
    AssertEq(axes[1].Name,"j");
    var edge=loop.GetFieldList("Constraint_exprs")[1];
    AssertEq(edge.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiGtOp);
    AssertTrue(ReferenceEquals(axes[1],edge.GetFieldList("Operands")[1].GetFieldRef("Actual_group")),"axis identity");
    AssertEq(graph.GetFactory(UhdmObjectType.ForStmt).Count(),2);
});

RunTest("nested_queue_keeps_axes_and_singleton_rows", () =>
{
    const string source="""
        class C;
          rand int table_q[$][$];
          rand int q[$];
          rand int floor;
          constraint limit { floor>1; q.size()>=floor; q.size()<12; }
          function new();
            table_q = '{ '{1,2}, '{5} };
          endfunction
        endclass
        module t; C c; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "nested queue");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var table=graph.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="table_q");
    AssertEq(table.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiQueueArray);
    var row=table.GetFieldList("Variables").Single();
    AssertEq(row.ObjectType,UhdmObjectType.ArrayVar);
    AssertEq(row.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiQueueArray);
    var items=graph.GetFactory(UhdmObjectType.Assignment).Single().GetFieldRef("Rhs")!.GetFieldList("Operands");
    AssertEq(items.Count,2);
    AssertEq(items[1].GetFieldList("Operands").Single().GetFieldString("VpiValue"),"INT:5");
    var bound=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items")[1];
    AssertEq(bound.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiGeOp);
    AssertEq(bound.GetFieldList("Operands")[1].Name,"floor");
});

RunTest("equality_choice_preserves_both_branches", () =>
{
    const string source="""
        class Point; rand int a,b; endclass
        class Vector extends Point;
          rand int c;
          constraint choose { a==c || c==b; }
        endclass
        module t;
          initial begin
            automatic Vector p=new;
            if (!p.randomize() with { c == -7; }) $stop;
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "choice");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var block=graph.GetFactory(UhdmObjectType.Constraint).Single(b=>b.Name=="choose");
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.equality_choice.1");
    var logical=block.GetFieldList("Constraint_items").Single();
    AssertEq(logical.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiLogOrOp);
    var arms=logical.GetFieldList("Operands");
    AssertEq(arms.Count,2);
    AssertEq(string.Join(",",arms.SelectMany(x=>x.GetFieldList("Operands")).Select(x=>x.Name)),"a,c,c,b");
    var pin=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single(c=>c.Name=="randomize")
        .GetFieldRef("With")!.GetFieldList("Constraint_items").Single().GetFieldList("Operands")[1];
    AssertEq(pin.GetFieldString("VpiValue"),"INT:4294967289");
    AssertEq(pin.GetFieldString("VpiDecompile"),"-7");
});

RunTest("tail_exit_binds_enclosing_sequence", () =>
{
    const string source="""
        module t; int n;
          initial randsequence(start)
            start: first again;
            first: { n++; return; };
            again: { n++; if (n==12) break; } again;
          endsequence
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "recursive production");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var block=graph.GetFactory(UhdmObjectType.NamedBegin).Single(b=>b.Name=="$vfe$randsequence");
    var exit=graph.GetFactory(UhdmObjectType.Disable).Single();
    AssertTrue(ReferenceEquals(block,exit.GetFieldRef("VpiExpr")!.GetFieldRef("Actual_group")),"break target");
    AssertEq(graph.GetFactory(UhdmObjectType.WhileStmt).Count(),1);
    AssertEq(graph.GetFactory(UhdmObjectType.BreakStmt).Count(),1);
    foreach (var suffix in new[]{"again first;","again; again: first;"})
    {
        var bad=source.Replace("} again;","} "+suffix);
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var diag) && diag!.Message.Contains(suffix.StartsWith("again;") ? "production again is defined twice" : "VFE_UNSUPPORTED_RANDSEQUENCE"),suffix);
    }
});

RunTest("conditional_distribution_retains_polarity", () =>
{
    const string source="""
        class Draw;
          rand bit [7:0] x;
          rand bit a,b;
          constraint c { if (a) x dist { 1:=1 }; else (b=='0) -> x dist { 3:=2 }; }
          constraint d { a==1'b0; b==1'b0; }
        endclass
        module t; Draw f; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "guarded bins");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var block=graph.GetFactory(UhdmObjectType.Constraint).Single(b=>b.Name=="c");
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.dist.5");
    var rows=block.GetFieldList("Constraint_items");
    var yes=rows[0].GetFieldList("Tf_call_args");
    var no=rows[1].GetFieldList("Tf_call_args");
    AssertEq(yes[5].GetFieldString("VpiValue"),"INT:1");
    AssertEq(no[4].Name,"a");
    AssertEq(no[5].GetFieldString("VpiValue"),"INT:0");
    AssertEq(no[6].Name,"b");
    AssertEq(no[7].GetFieldString("VpiValue"),"INT:0");
});

RunTest("array_distribution_preserves_live_storage", () =>
{
    const string source="""
        class Bag;
          rand int x,y;
          int items[2]='{7,11};
          int queue[$]='{3,5,9};
          constraint rows { x dist {items}; y dist {queue}; }
        endclass
        module t; Bag f; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "collection");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var block=graph.GetFactory(UhdmObjectType.Constraint).Single();
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.dist.bundle.1");
    var rows=block.GetFieldList("Constraint_items");
    for (int i=0;i<2;i++)
    {
        AssertEq(rows[i].Name,"vfe.dist.members");
        var array=rows[i].GetFieldList("Tf_call_args")[1].GetFieldRef("Actual_group")!;
        AssertEq(array.Name,i==0?"items":"queue");
        AssertEq(array.GetFieldRef("Expr")!.GetFieldList("Operands").Count,i+2);
    }
});

RunTest("plain_struct_draw_keeps_nested_enum_domain", () =>
{
    const string source="""
        typedef enum bit [7:0] { FIRST=2, LAST=71 } Key;
        typedef struct packed { longint payload; Key tag_id; } Inner;
        typedef struct { Inner item; int code; } Packet;
        class Bundle; rand Packet packet; endclass
        module t; Bundle b; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "plain aggregate");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var field=graph.GetFactory(UhdmObjectType.ClassDefn).Single().GetFieldList("Variables").Single();
    AssertEq(field.GetFieldList("Attributes").Single().Name,"vfe.struct_value.1");
    AssertEq(field.GetFieldInt("VpiSize"),104L);
    var outer=field.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
    var nested=outer.GetFieldList("Members")[0].GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
    var key=nested.GetFieldList("Members")[1].GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
    AssertEq(key.ObjectType,UhdmObjectType.EnumTypespec);
    AssertEq(key.GetFieldList("Enum_consts")[1].Name,"LAST");
});

RunTest("required_width_specializes_cycles", () =>
{
    const string template="""
        class Draw #(parameter int W);
          randc bit [W-1:0] value;
          function int width(); return W; endfunction
        endclass
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(template+" module t; Draw #(17) a; Draw #(.W(32)) b; endmodule")],
        new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "required width");
    var classes=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ClassDefn);
    foreach (int width in new[]{17,32})
    {
        var cls=classes.Single(c=>c.Name=="Draw#("+width+")");
        var field=cls.GetFieldList("Variables").Single();
        AssertEq(field.GetFieldInt("VpiSize"),(long)width);
        AssertEq(field.GetFieldInt("VpiRandType"),3L);
        AssertEq(cls.GetFieldList("Task_funcs").Single().Name,"width");
    }
    foreach (string use in new[]{"Draw", "Draw #()", "Draw #(.X(4))"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(template+" module t; "+use+" a; endmodule")],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var failure) &&
            failure!.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT"),use);
    }
});

RunTest("packed_reduction_preserves_source_and_iteration", () =>
{
    const string source="""
        class C #(N=65);
          rand bit [N-1:0] word;
          rand bit odd;
          constraint c { odd==^word; }
          function bit check();
            bit result;
            foreach(word[i]) result ^= word[i];
            return result;
          endfunction
        endclass
        module t; C obj; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "packed reduction");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var rule=graph.GetFactory(UhdmObjectType.Constraint).Single();
    AssertEq(rule.GetFieldList("Attributes").Single().Name,"vfe.reduction_pin.1");
    var unary=rule.GetFieldList("Constraint_items").Single().GetFieldList("Operands")[1];
    AssertEq(unary.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiUnaryXorOp);
    AssertEq(unary.GetFieldList("Operands").Single().GetFieldRef("Actual_group")!.GetFieldInt("VpiSize"),65L);
    var loop=graph.GetFactory(UhdmObjectType.ForStmt).Single();
    AssertEq(loop.GetFieldRef("VpiCondition")!.GetFieldList("Operands")[1].GetFieldString("VpiValue"),"INT:-1");
});

RunTest("unguarded_previous_preserves_parameter_and_stride", () =>
{
    const string source="""
        parameter int LIMIT=23;
        class A;
          rand int data[5];
          rand int code;
          constraint c { code<=LIMIT; foreach(data[i]) data[i]==data[i-2]; }
        endclass
        module t; A obj; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "predecessor");
    var rule=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constraint).Single();
    var rows=rule.GetFieldList("Constraint_items");
    AssertEq(rows[0].GetFieldList("Operands")[1].GetFieldString("VpiValue"),"INT:23");
    var previous=rows[1].GetFieldList("Operands")[1];
    AssertEq(previous.Name,"vfe.array.previous");
    var args=previous.GetFieldList("Tf_call_args");
    AssertEq(args[0].Name,"data");
    AssertEq(args[1].GetFieldString("VpiValue"),"INT:2");
});

RunTest("interface_prototype_and_base_constructor", () =>
{
    const string source="""
        interface class R; pure virtual function int read(); endclass
        interface class W extends R; pure virtual function void write(int x); endclass
        class B; function new(int x); endfunction endclass
        class C extends B implements W;
          function new(); super.new(31); endfunction
          virtual function int read(); return 5; endfunction
          virtual function void write(int x); endfunction
        endclass
        module t; C obj; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "interface");
    var classes=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ClassDefn);
    var w=classes.Single(n=>n.Name=="W");
    AssertTrue(w.GetFieldBool("VpiVirtual"));
    AssertEq(w.GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!.GetFieldRef("Actual_typespec")!.Name,"R");
    var proto=w.GetFieldList("Task_funcs").Single();
    AssertTrue(proto.GetFieldBool("VpiVirtual") && proto.GetFieldRef("Stmt")==null);
    AssertEq(proto.GetFieldList("Io_decls").Single().GetFieldInt("VpiSize"),32L);
    var c=classes.Single(n=>n.Name=="C");
    AssertTrue(c.GetFieldList("Class_typespecs").Any(n=>n.GetFieldRef("Class_defn")==w));
    var ctor=c.GetFieldList("Task_funcs").Single(n=>n.Name=="new");
    var first=ctor.GetFieldRef("Stmt")!.GetFieldList("Stmts")[0];
    AssertEq(first.ObjectType,UhdmObjectType.MethodTaskCall);
    AssertEq(first.GetFieldRef("Prefix")!.Name,"super");
    AssertEq(first.GetFieldList("Tf_call_args").Single().GetFieldString("VpiValue"),"INT:31");
});

RunTest("object_pin_order_and_guard_survive_roundtrip", () =>
{
    const string source="""
        class Node; rand bit flag; rand int unsigned n; endclass
        class Root;
          rand Node leaf;
          rand bit go;
          constraint d { soft leaf.n==93; soft leaf.n==12; }
          constraint h { if(go) leaf.flag==1; }
        endclass
        module t; Root item; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "object pins");
    var rules=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constraint);
    var defaults=rules.Single(r=>r.Name=="d");
    AssertEq(defaults.GetFieldList("Attributes").Single().Name,"vfe.soft_pins.1");
    var pins=defaults.GetFieldList("Constraint_items");
    AssertEq(pins.Count,2);
    AssertEq(pins[0].GetFieldList("Operands")[1].GetFieldString("VpiValue"),"INT:93");
    AssertEq(pins[1].GetFieldList("Operands")[1].GetFieldString("VpiValue"),"INT:12");
    var hard=rules.Single(r=>r.Name=="h");
    AssertEq(hard.GetFieldList("Attributes").Single().Name,"vfe.object_pins.1");
    var guard=hard.GetFieldList("Constraint_items").Single();
    AssertEq(guard.GetFieldRef("Condition")!.Name,"go");
    var path=guard.GetFieldList("Constraint_exprs").Single().GetFieldList("Operands")[0].GetFieldList("Path_elems");
    AssertEq(string.Join(".",path.Select(x=>x.Name)),"leaf.flag");
});

RunTest("shift_limit_preserves_unsigned_width_and_count", () =>
{
    const string source="""
        class F;
          rand logic [31:0] value;
          int unsigned size;
          constraint c { if (64'd64 > {32'd0,size}) { {32'd0,value} < (64'd1<<size); } }
        endclass
        module t; F item; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "shift bound");
    var rule=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constraint).Single();
    AssertEq(rule.GetFieldList("Attributes").Single().Name,"vfe.shift_limit.1");
    var guard=rule.GetFieldList("Constraint_items").Single();
    var count=guard.GetFieldRef("Condition")!.GetFieldList("Operands")[1].GetFieldList("Operands")[1];
    var bound=guard.GetFieldList("Constraint_exprs").Single().GetFieldList("Operands")[1];
    AssertEq(bound.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiLShiftOp);
    AssertEq(bound.GetFieldList("Operands")[0].GetFieldInt("VpiSize"),64L);
    AssertEq(count.GetFieldRef("Actual_group")!.Name,"size");
    AssertTrue(count.GetFieldRef("Actual_group")==bound.GetFieldList("Operands")[1].GetFieldRef("Actual_group"));
});

RunTest("fixed_handle_predecessor_binds_loop_and_storage", () =>
{
    const string source="""
        class Item; rand bit [2:0] v; endclass
        class Pool;
          rand Item rows[3];
          constraint chain { foreach (rows[k]) if (k!=0) rows[k].v>rows[k-1].v; }
        endclass
        module t; Pool p; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "handle array");
    var rule=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constraint).Single();
    AssertEq(rule.GetFieldList("Attributes").Single().Name,"vfe.fixed_objects.1");
    var loop=rule.GetFieldList("Constraint_items").Single();
    var binder=loop.GetFieldList("VpiLoopVars").Single();
    var field=loop.GetFieldRef("Variable")!.GetFieldRef("Actual_group")!;
    var guard=loop.GetFieldList("Constraint_exprs").Single();
    AssertEq(guard.ObjectType,UhdmObjectType.ConstrIf);
    AssertTrue(guard.GetFieldRef("Condition")!.GetFieldList("Operands")[0].GetFieldRef("Actual_group")==binder);
    var args=guard.GetFieldList("Constraint_exprs").Single().GetFieldList("Operands");
    var previous=args[0].GetFieldList("Path_elems")[0];
    AssertTrue(previous.GetFieldRef("Actual_group")==field && field.Name=="rows");
    AssertTrue(previous.GetFieldRef("VpiIndex")!.GetFieldList("Operands")[0].GetFieldRef("Actual_group")==binder);
    AssertTrue(args[1].GetFieldList("Path_elems")[0].GetFieldRef("VpiIndex")!.GetFieldRef("Actual_group")==binder);
    foreach (string change in new[]{"j-1","k--"})
    {
        var unsupported=SyntaxTree.FromText(source.Replace("k-1",change,StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([unsupported],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT"),change);
    }
    foreach (string change in new[]{"k-2","k+1"}) AssertGeneral(source.Replace("k-1",change,StringComparison.Ordinal),change);
});

RunTest("state_queue_repeated_names_create_distinct_binders", () =>
{
    const string source="""
        class Q;
          int first[$];
          int second[$];
          rand int x;
          constraint bounds {
            foreach(first[i]) x>i;
            foreach(second[i]) x<i;
          }
        endclass
        module t; Q q; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "state queues");
    var block=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constraint).Single();
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.queue_bounds.1");
    var loops=block.GetFieldList("Constraint_items");
    AssertEq(loops.Count,2);
    AssertTrue(loops[0].GetFieldList("VpiLoopVars")[0]!=loops[1].GetFieldList("VpiLoopVars")[0]);
    for (int i=0;i<2;i++)
    {
        var term=loops[i].GetFieldList("Constraint_exprs").Single();
        AssertTrue(term.GetFieldList("Operands")[1].GetFieldRef("Actual_group")==loops[i].GetFieldList("VpiLoopVars")[0]);
        AssertEq(loops[i].GetFieldRef("Variable")?.GetFieldRef("Actual_group")?.Name,i==0?"first":"second");
    }
    var malformed=SyntaxTree.FromText(source.Replace("x<i","x<j",StringComparison.Ordinal));
    var bad=UhdmElaborator.ElaborateResult([malformed],new ElaborationOptions {TopModule="t"});
    AssertTrue(!bad.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT"));
});

RunTest("whole_array_unique_retains_declaration_and_bounds", () =>
{
    const string source="""
        typedef enum bit [3:0] { A=0, B=2, C=9, D=15 } code_t;
        class Pool;
          rand code_t x[2];
          rand code_t y[2];
          constraint group_c { unique {x}; {x[0]>0}; x[1]>0; }
        endclass
        module t; Pool p; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "whole unique");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var rule=graph.GetFactory(UhdmObjectType.Constraint).Single();
    AssertEq(rule.GetFieldList("Attributes").Single().Name,"vfe.unique_array.1");
    var terms=rule.GetFieldList("Constraint_items");
    AssertEq(terms.Count,3);
    var decl=terms[0].GetFieldList("Operands").Single().GetFieldRef("Actual_group")!;
    AssertEq(decl.Name,"x");
    AssertEq(decl.GetFieldList("Variables").Single().ObjectType,UhdmObjectType.EnumVar);
    for (int i=0;i<2;i++)
    {
        var sub=terms[i+1].GetFieldList("Operands")[0];
        AssertTrue(sub.GetFieldRef("Actual_group")==decl);
        AssertEq(sub.GetFieldRef("VpiIndex")?.GetFieldString("VpiValue"),"INT:"+i);
    }
    foreach (string change in new[]{"y[j]","x[j]"})
    {
        var unsupported=SyntaxTree.FromText(source.Replace("x[1]",change,StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([unsupported],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT"),change);
    }
    AssertGeneral(source.Replace("x[1]","y[1]",StringComparison.Ordinal));
});

RunTest("aggregate_members_keep_storage_and_qualifiers", () =>
{
    const string source="""
        typedef struct { rand bit [7:0] key; rand int val; int fixed_value; } S;
        class C;
          rand S entry;
          constraint domain { entry.key inside {8'h0f,8'h81}; entry.val inside {[1:7]}; }
        endclass
        module t; C c; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "member domains");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var rule=graph.GetFactory(UhdmObjectType.Constraint).Single();
    AssertEq(rule.GetFieldList("Attributes").Single().Name,"vfe.member_domains.1");
    var args=rule.GetFieldList("Constraint_items")[0].GetFieldList("Operands");
    AssertEq(args.Count,3);
    var path=args[0].GetFieldList("Path_elems");
    AssertEq(path[1].Name,"key");
    var field=path[0].GetFieldRef("Actual_group")!;
    AssertEq(field.Name,"entry");
    AssertTrue(field.GetFieldList("Attributes").Any(x=>x.Name=="vfe.scalar_layout.1"));
    var members=field.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldList("Members");
    AssertEq(members.Count,3);
    AssertTrue(members[0].GetFieldBool("VpiRandType") && members[1].GetFieldBool("VpiRandType"));
    AssertTrue(!members[2].GetFieldBool("VpiRandType"));
    foreach (string change in new[]{"key[2];","key[];"})
    {
        var unsupported=SyntaxTree.FromText(source.Replace("key;",change,StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([unsupported],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT"),change);
    }
});

RunTest("solve_order_retains_identity_and_nested_conditions", () =>
{
    const string source="""
        class C;
          rand bit [2:0] data;
          rand bit [1:0] mode;
          constraint order_c { solve mode before data; }
          constraint branch_c {
            if (mode==0) data==1;
            else if (mode==1) data inside {[3'd2:3'h5]};
            else data>3;
          }
        endclass
        module t; C c; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "solve order");
    var rules=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constraint);
    var edge=rules.Single(x=>x.Name=="order_c").GetFieldList("Constraint_items").Single();
    AssertEq(edge.ObjectType,UhdmObjectType.ConstraintOrdering);
    AssertEq(edge.GetFieldList("Solve_befores").Single().GetFieldRef("Actual_group")?.Name,"mode");
    AssertEq(edge.GetFieldList("Solve_afters").Single().GetFieldRef("Actual_group")?.Name,"data");
    var branch=rules.Single(x=>x.Name=="branch_c");
    AssertEq(branch.GetFieldList("Attributes").Single().Name,"vfe.solve_chain.1");
    var nested=branch.GetFieldList("Constraint_items").Single().GetFieldList("Else_constraint_exprs").Single();
    AssertEq(nested.ObjectType,UhdmObjectType.ConstrIfElse);
    var range=nested.GetFieldList("Constraint_exprs").Single().GetFieldList("Operands")[1];
    AssertEq(range.GetFieldRef("Right_expr")?.GetFieldInt("VpiSize"),3L);
    foreach (string changed in new[]{"mode before mode","absent before data","mode before data+1"})
    {
        var malformed=SyntaxTree.FromText(source.Replace("mode before data",changed,StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([malformed],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT"),changed);
    }
    AssertGeneral(source.Replace("mode before data","mode before data[0]",StringComparison.Ordinal));
});

RunTest("mixed_nested_intervals_preserve_paths_and_order", () =>
{
    const string source="""
        class C; rand int x; endclass
        class D;
          rand C child;
          rand int bound;
          constraint linked { bound>child.x; child.x inside {[-7:4]}; }
        endclass
        module t; D d; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "nested interval");
    var block=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constraint).Single();
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.object_graph.1");
    var terms=block.GetFieldList("Constraint_items");
    AssertEq(terms.Count,2);
    AssertEq(terms[0].GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiGtOp);
    AssertEq(terms[1].GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiInsideOp);
    var args=terms[1].GetFieldList("Operands");
    AssertEq(string.Join(".",args[0].GetFieldList("Path_elems").Select(x=>x.Name)),"child.x");
    AssertEq(args[1].GetFieldRef("Left_expr")?.GetFieldString("VpiValue"),"INT:-7");
    AssertEq(args[1].GetFieldRef("Right_expr")?.GetFieldString("VpiValue"),"INT:4");
    foreach (string change in new[]{"[5:missing]","[-7:4],bound++","[4'bx:4]"})
    {
        var malformed=SyntaxTree.FromText(source.Replace("[-7:4]",change,StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([malformed],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT"),change);
    }
    foreach (string change in new[]{"[5:4]","[-7:4],9","[bound:4]"}) AssertGeneral(source.Replace("[-7:4]",change,StringComparison.Ordinal),change);
});

RunTest("bounded_power_keeps_signed_exponent_and_cast", () =>
{
    const string source="""
        class P;
          rand int exponent;
          rand bit [8:0] answer;
          constraint link { exponent inside {[-3:12]}; answer==9'(2**exponent); }
        endclass
        module t; P p; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "bounded power");
    var rule=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constraint).Single();
    AssertEq(rule.GetFieldList("Attributes").Single().Name,"vfe.bounded_power.1");
    var terms=rule.GetFieldList("Constraint_items");
    var range=terms[0].GetFieldList("Operands");
    AssertEq(range[1].GetFieldRef("Left_expr")?.GetFieldString("VpiValue"),"INT:-3");
    var cast=terms[1].GetFieldList("Operands")[1];
    AssertEq(cast.GetFieldInt("VpiSize"),9L);
    var power=cast.GetFieldList("Operands").Single();
    AssertEq(power.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiPowerOp);
    var selector=power.GetFieldList("Operands")[1].GetFieldRef("Actual_group");
    AssertTrue(selector!=null && selector.GetFieldBool("VpiSigned") && selector==range[0].GetFieldRef("Actual_group"));
    foreach (string change in new[]{"2**missing","2**exponent++"})
    {
        var malformed=SyntaxTree.FromText(source.Replace("2**exponent",change,StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([malformed],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT"),change);
    }
    foreach (string change in new[]{"2**answer","0**exponent"}) AssertGeneral(source.Replace("2**exponent",change,StringComparison.Ordinal),change);
});

RunTest("guarded_pin_retains_queue_and_selector_declarations", () =>
{
    const string source="""
        module t;
          int fifo[$];
          class G;
            rand int x;
            rand bit active;
            constraint check_x {if (active) { ((fifo.size()==0) ? x==2 : 1'b1); }}
          endclass
          G g;
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "guarded pin");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var rule=graph.GetFactory(UhdmObjectType.Constraint).Single();
    AssertEq(rule.GetFieldList("Attributes").Single().Name,"vfe.guarded_pin.1");
    var terms=rule.GetFieldList("Constraint_items");
    AssertEq(terms.Count,3);
    var flag=terms[0].GetFieldList("Operands")[0].GetFieldRef("Actual_group");
    var prefix=terms[1].GetFieldList("Operands")[0].GetFieldRef("Prefix");
    var queue=prefix?.GetFieldRef("Actual_group");
    var target=terms[2].GetFieldList("Operands")[0].GetFieldRef("Actual_group");
    AssertTrue(flag?.Name=="active" && target?.Name=="x" && flag.Parent==target.Parent);
    AssertTrue(queue?.Name=="fifo" && queue.Parent?.ObjectType==UhdmObjectType.ModuleInst);
    foreach (var changed in new[]{"fifo.pop_back()","missing.size()","fifo.size(3)"})
    {
        var malformed=SyntaxTree.FromText(source.Replace("fifo.size()",changed,StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([malformed],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var diagnostic) && diagnostic!.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT"),changed);
    }
});

RunTest("sibling_process_handles_and_detached_join_roundtrip", () =>
{
    const string source="""
        module t;
          int seen;
          initial begin
            fork
              begin process p; p=process::self(); p.srandom(3); end
              begin process p; p=process::self(); p.srandom(9); end
            join
            fork randcase 1: seen++; endcase join_none
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "fork handles");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var forks=graph.GetFactory(UhdmObjectType.ForkStmt);
    var pair=forks.Single(n=>n.GetFieldInt("VpiJoinType")==UhdmVpi.VpiJoin).GetFieldList("Stmts");
    AssertEq(pair.Count,2);
    var left=pair[0].GetFieldList("Variables").Single();
    var right=pair[1].GetFieldList("Variables").Single();
    AssertTrue(left!=right && left.Name=="p" && right.Name=="p");
    foreach (var block in pair)
    {
        var variable=block.GetFieldList("Variables").Single();
        var assign=block.GetFieldList("Stmts").First();
        AssertTrue(ReferenceEquals(variable,assign.GetFieldRef("Lhs")?.GetFieldRef("Actual_group")));
    }
    var weighted=forks.Single(n=>n.GetFieldInt("VpiJoinType")==UhdmVpi.VpiJoinNone).GetFieldList("Stmts").Single();
    AssertEq(weighted.GetFieldInt("VpiRandType"),2L);
});

RunTest("ordered_empty_and_static_constraint_ownership", () =>
{
    const string source="""
        class Packet;
          rand int a, b;
          constraint empty {}
          constraint weights {a dist {1,2};}
          constraint priority_rule {solve a before b;}
        endclass
        class Settings;
          static rand bit [3:0] a;
          rand bit [3:0] b;
          static constraint mask {a>5;}
          constraint other {b<4;}
        endclass
        module t; Packet p; Settings s; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "mode ownership");
    var classes=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ClassDefn);
    var blocks=classes.Single(n=>n.Name=="Packet").GetFieldList("Constraints");
    AssertEq(blocks.Count,3);
    foreach (var block in blocks)
        AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.ordered_dist.1");
    var settings=classes.Single(n=>n.Name=="Settings");
    foreach (var rule in settings.GetFieldList("Constraints"))
        AssertEq((int)rule.GetFieldInt("VpiAllocScheme"),rule.Name=="mask" ? 3 : 2);
    foreach (var field in settings.GetFieldList("Variables"))
        AssertTrue(field.GetFieldBool("VpiAutomatic")==(field.Name=="b"));
});

RunTest("class_constraint_contracts_and_external_bodies", () =>
{
    const string source="""
        virtual class Root;
          pure constraint bound;
        endclass
        virtual class Mid extends Root;
        endclass
        class P extends Mid;
          rand int x;
          extern constraint bound;
          extern function void step();
          constraint empty {}
          constraint optional_rule;
        endclass
        constraint P::bound {x==23;}
        function void P::step(); x=7; endfunction
        module t; P p; initial begin p=new; p.step(); end endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "class contracts");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var classes=graph.GetFactory(UhdmObjectType.ClassDefn);
    foreach (string name in new[]{"Root","Mid"})
    {
        var type=classes.Single(n=>n.Name==name);
        AssertTrue(type.GetFieldBool("VpiVirtual"));
        AssertEq(type.GetFieldList("Attributes").Single(n=>n.Name=="vfe.pure_constraint.1").GetFieldString("VpiValue"),"bound");
    }
    var p=classes.Single(n=>n.Name=="P");
    AssertTrue(!p.GetFieldBool("VpiVirtual"));
    AssertEq(p.GetFieldList("Task_funcs").Single().Name,"step");
    AssertTrue(p.GetFieldList("Constraints").Single(n=>n.Name=="bound").LineNo==13);
    AssertEq(p.GetFieldList("Constraints").Single(n=>n.Name=="empty").GetFieldList("Attributes").Single().Name,"vfe.empty_constraint.1");
    AssertEq(p.GetFieldList("Attributes").Single(n=>n.Name=="vfe.implicit_constraint.1").GetFieldString("VpiValue"),"optional_rule");
    foreach (var (decl,reason) in new[]{
        ("class A; pure constraint a; endclass","VFE_INVALID_PURE_CONSTRAINT"),
        ("class A; extern constraint a; endclass","VFE_MISSING_EXTERNAL_CONSTRAINT"),
        ("class A; constraint a; constraint a; endclass","VFE_DUPLICATE_CONSTRAINT"),
        ("class A; endclass function void A::f(); endfunction","VFE_UNBOUND_EXTERNAL_MEMBER"),
        ("class A; extern function void f(); endclass function void A::f(int x); endfunction","VFE_INVALID_EXTERNAL_METHOD")})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(decl+" module t; endmodule")],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var diag) && diag!.Message.Contains(reason),reason);
    }
});

RunTest("reset_unknown_preserves_fill_width", () =>
{
    const string source="module t; logic [63:0] wide='x; reg flag='X; bit plain='x; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "X declaration");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var fills=graph.GetFactory(UhdmObjectType.Constant).Where(n=>n.GetFieldString("VpiValue")=="BIN:x").ToArray();
    AssertEq(fills.Length,3);
    AssertTrue(fills.All(n=>n.GetFieldInt("VpiSize")==-1));
    AssertTrue(graph.GetFactory(UhdmObjectType.LogicVar).Any(v=>v.Name=="wide" && v.GetFieldInt("VpiSize")==64));
    AssertTrue(graph.GetFactory(UhdmObjectType.BitVar).Any(v=>v.Name=="plain"));
});

RunTest("sequence_quotient_and_guarded_elements", () =>
{
    const string source="""
        class C;
          rand int n;
          rand logic [63:0] a[];
          rand int q[$];
          constraint len {a.size()==n/7; n inside {[0:39]};}
          constraint guarded {foreach(a[i]) if(i==2) a[i]=='0;}
          constraint progression {foreach(q[k]) q[k]==k*5;}
        endclass
        module t; C c; initial begin c=new; if(!c.randomize()) $stop; end endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "array clauses");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var blocks=graph.GetFactory(UhdmObjectType.ClassDefn).Single().GetFieldList("Constraints");
    var terms=blocks.Select(block=>block.GetFieldList("Constraint_items").First().GetFieldList("Operands")).ToArray();
    AssertEq(terms.Length,3);
    AssertEq(terms[0][0].Name,"vfe.array.size_div");
    AssertEq(terms[0][0].GetFieldList("Tf_call_args")[1].GetFieldString("VpiValue"),"INT:7");
    AssertEq(terms[0][1].Name,"n");
    AssertEq(terms[1][0].Name,"vfe.array.when_index");
    AssertEq(terms[1][0].GetFieldList("Tf_call_args")[1].GetFieldString("VpiValue"),"INT:2");
    AssertEq(terms[2][0].Name,"vfe.array.index_product");
    AssertEq(terms[2][1].GetFieldString("VpiValue"),"INT:5");
});

RunTest("selected_unique_groups_preserve_membership", () =>
{
    const string source="""
        class C;
          rand bit [1:0] a[7];
          constraint selected {unique {a[6], a[0], a[3]};}
        endclass
        module t; C c; initial begin c=new; if (!c.randomize()) $stop; end endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "unique group");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var block=graph.GetFactory(UhdmObjectType.ClassDefn).Single().GetFieldList("Constraints").Single();
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.unique_elements.1");
    var group=block.GetFieldList("Constraint_items").Single();
    AssertEq(group.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiListOp);
    var indices=group.GetFieldList("Operands");
    AssertEq(indices.Count,3);
    AssertTrue(indices.All(i=>i.Name=="a" && i.ObjectType==UhdmObjectType.BitSelect));
    AssertEq(string.Join(",",indices.Select(i=>i.GetFieldRef("VpiIndex")!.GetFieldString("VpiValue").Split(':').Last())),"6,0,3");
});

RunTest("state_validation_preserves_null_and_relations", () =>
{
    const string source="""
        class C;
          rand int x;
          int lo,hi;
          constraint bounds {x>=lo; x<=hi;}
          function int check(); return randomize(null); endfunction
        endclass
        module t; C c; int ok; initial begin
          c=new;
          ok=c.randomize(null);
          ok=c.randomize(0);
        end endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "state validation");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single();
    var block=cls.GetFieldList("Constraints").Single();
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.member_bounds.1");
    var terms=block.GetFieldList("Constraint_items");
    AssertEq(terms.Count,2);
    AssertEq(terms[0].GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiGeOp);
    AssertEq(terms[1].GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiLeOp);
    var calls=graph.GetFactory(UhdmObjectType.MethodFuncCall).Where(n=>n.Name=="randomize").ToArray();
    AssertEq(calls.Length,3);
    AssertEq(calls.Count(n=>n.GetFieldList("Tf_call_args").Single().Name=="vfe.check_only.1"),2);
    AssertEq(calls.Count(n=>n.GetFieldList("Tf_call_args").Single().ObjectType==UhdmObjectType.Constant),1);
});

RunTest("empty_scope_draw_is_explicit_and_unconstrained", () =>
{
    const string source="module t; int ok; initial begin ok=std::randomize(); std::randomize(); end endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "empty scope");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach(var type in new[]{UhdmObjectType.MethodFuncCall,UhdmObjectType.MethodTaskCall})
    {
        var draw=graph.GetFactory(type).Single();
        AssertEq(draw.Name,"vfe.std.empty.1");
        AssertTrue(draw.GetFieldRef("With")==null && draw.GetFieldRef("Prefix")==null,"unexpected operand");
        AssertEq(draw.GetFieldList("Tf_call_args").Count,0);
    }
    var bad=SyntaxTree.FromText(source.Replace("ok=std::randomize();","ok=std::randomize() with {ok==0;};",StringComparison.Ordinal));
    var rejected=UhdmElaborator.ElaborateResult([bad],new ElaborationOptions {TopModule="t"});
    AssertTrue(!rejected.TryGetValue(out _,out var why) &&
        why?.Message.Contains("VFE_UNSUPPORTED_SCOPE_RANDOMIZE",StringComparison.Ordinal)==true,"dropped predicate");
});

RunTest("mixed_parameter_forwarding_tracks_input_identity", () =>
{
    const string source="""
        class Item #(type T=int, int W=8); rand T data; rand bit [W-1:0] mask; endclass
        class Driver #(type T=int, int W=8);
          function int draw(T v, bit [W-1:0] m);
            Item #(.W(W),.T(T)) it;
            it=new;
            return it.randomize() with {data==local::v; mask==local::m;};
          endfunction
        endclass
        module t; Driver #(int,13) d; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "forward");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var types=graph.GetFactory(UhdmObjectType.ClassDefn).ToDictionary(x=>x.Name);
    foreach(int width in new[]{8,13})
    {
        var suffix=width==8 ? "" : "#(int,13)";
        var item=types["Item"+suffix];
        AssertEq(item.GetFieldList("Parameters").Count,2);
        AssertEq(item.GetFieldList("Variables").Single(x=>x.Name=="mask").GetFieldInt("VpiSize"),(long)width);
        var fn=types["Driver"+suffix].GetFieldList("Task_funcs").Single();
        var actual=fn.GetFieldList("Io_decls")[1];
        AssertEq(actual.GetFieldInt("VpiSize"),(long)width);
        AssertTrue(graph.GetFactory(UhdmObjectType.MethodFuncCall).Any(c=>ReferenceEquals(
            c.GetFieldRef("With")?.GetFieldList("Constraint_items")[1].GetFieldList("Operands")[1].GetFieldRef("Actual_group"),actual)),
            "wrong capture");
    }
    foreach(var invalid in new[]{"int,0","int,missing",".W(2),.W(7)",".T(int),.BAD(9)"})
    {
        var tree=SyntaxTree.FromText(source.Replace("Driver #(int,13)","Driver #("+invalid+")",StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([tree],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var why) &&
            why?.Message.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT",StringComparison.Ordinal)==true,"accepted "+invalid);
    }
});

RunTest("type_parameterized_base_preserves_specialization", () =>
{
    const string source="""
        package p;
          class Item; int value; endclass
          class Base #(type T=int); T data; endclass
          class A extends Base #(Item); endclass
          class B extends Base #(.T(Item)); endclass
          class D extends Base #(int); endclass
        endpackage
        module t; import p::*; A a; B b; D d; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "type base");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var types=graph.GetFactory(UhdmObjectType.ClassDefn).ToDictionary(c=>c.Name);
    UhdmNode ParentOf(string name)=>types["p::"+name].GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!
        .GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
    var parent=ParentOf("A");
    AssertTrue(ReferenceEquals(parent,ParentOf("B")),"duplicate specializations");
    AssertTrue(ReferenceEquals(types["p::Base"],ParentOf("D")),"default specialization");
    AssertTrue(!ReferenceEquals(parent,ParentOf("D")),"merged different actual types");
    var field=parent.GetFieldList("Variables").Single();
    AssertTrue(ReferenceEquals(types["p::Item"],field.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!
        .GetFieldRef("Class_defn")),"wrong actual handle");
    AssertEq(parent.GetFieldList("Parameters").Single().Name,"T");
    foreach (var (actual,kind) in new[]{("shortint unsigned",UhdmObjectType.ShortIntTypespec),("chandle",UhdmObjectType.ChandleTypespec)})
    {
        var suRes=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("Base #(Item)","Base #("+actual+")",StringComparison.Ordinal))],new ElaborationOptions {TopModule="t"});
        AssertTrue(suRes.TryGetValue(out var suDb,out var suErr),suErr?.Message ?? actual+" base");
        var suTypes=UhdmDatabase.Load(suDb!.ToPackedBytes()).GetFactory(UhdmObjectType.ClassDefn).ToDictionary(c=>c.Name);
        var suParent=suTypes["p::A"].GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
        AssertEq(suParent.GetFieldList("Variables").Single().GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.ObjectType,kind);
    }
    foreach (var invalid in new[]{"Missing","4",".BAD(Item)","Item,int"})
    {
        var tree=SyntaxTree.FromText(source.Replace("Base #(Item)","Base #("+invalid+")",StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([tree],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var why) &&
            why?.Message.Contains("VFE_UNSUPPORTED_CLASS_BASE",StringComparison.Ordinal)==true,"accepted "+invalid);
    }
});

RunTest("constraint_call_binds_method_and_all_inputs", () =>
{
    const string source="""
        class Pick;
          rand int a,b,c;
          function int project(input int x, input int y); return y; endfunction
          constraint rule { c == project(a,b); }
        endclass
        module t; Pick p; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "projection");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single();
    var block=cls.GetFieldList("Constraints").Single();
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.function_bounds.1");
    var call=block.GetFieldList("Constraint_items").Single().GetFieldList("Operands")[1];
    AssertTrue(ReferenceEquals(call.GetFieldRef("Function"),cls.GetFieldList("Task_funcs").Single()),"method identity");
    AssertEq(string.Join(",",call.GetFieldList("Tf_call_args").Select(n=>n.GetFieldRef("Actual_group")!.Name)),"a,b");
    foreach (var (before,after) in new[]{("return y;","a++; return y;"),
        ("input int y","output int y"),("project(a,b)","project(a)"),("project(a,b)","project(a,$urandom())")})
    {
        var tree=SyntaxTree.FromText(source.Replace(before,after,StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([tree],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var why) &&
            why?.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT",StringComparison.Ordinal)==true,"accepted "+after);
    }
    foreach (var (before,after) in new[]{("return y;","return b;"),("project(a,b)","project(a,c)"),("function int","virtual function int")})
        AssertGeneral(source.Replace(before,after,StringComparison.Ordinal),after);
});

RunTest("scope_set_intersection_has_one_declaration", () =>
{
    const string source="""
        module t;
          int x,y,ok;
          initial ok=std::randomize(x) with {x>5; x inside {2,[6:8],11};};
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "set intersection");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var draw=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single();
    var target=draw.GetFieldRef("Prefix")!.GetFieldRef("Actual_group");
    AssertEq(target!.Name,"x");
    var terms=draw.GetFieldRef("With")!.GetFieldList("Constraint_items");
    AssertEq(terms.Count,2);
    foreach(var term in terms)
        AssertTrue(ReferenceEquals(target,term.GetFieldList("Operands")[0].GetFieldRef("Actual_group")),"different target");
    AssertEq(terms[1].GetFieldList("Operands").Count,4);
    foreach (var invalid in new[]{"x inside {1,$urandom()}","x>missing"})
    {
        var tree=SyntaxTree.FromText(source.Replace("x>5; x inside {2,[6:8],11}",invalid,StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([tree],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var why) &&
            why?.Message.Contains("VFE_UNSUPPORTED_SCOPE_RANDOMIZE",StringComparison.Ordinal)==true,"accepted "+invalid);
    }
    foreach (var general in new[]{"x>5; y inside {1,2}","x inside {[8:1],4}","soft x inside {1,4}"})
    {
        var tree=SyntaxTree.FromText(source.Replace("x>5; x inside {2,[6:8],11}",general,StringComparison.Ordinal));
        var made=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree],new ElaborationOptions {TopModule="t"}).Database.ToPackedBytes());
        AssertEq(made.GetFactory(UhdmObjectType.MethodFuncCall).Single().Name,"vfe.std.general.1");
    }
});

RunTest("process_and_copy_use_distinct_packed_nodes", () =>
{
    const string source="""
        class Item; int value; endclass
        module t;
          process p;
          Item a,b;
          initial begin
            p=process::self();
            a=new;
            b=new a;
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "process handle");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var process=graph.GetFactory(UhdmObjectType.ClassDefn).Single(x=>x.Name=="std::process");
    AssertEq(process.GetFieldList("Attributes").Single().Name,"vfe.process.1");
    var call=graph.GetFactory(UhdmObjectType.SysFuncCall).Single(x=>x.Name=="vfe.process.self");
    AssertTrue(call.LineNo>0,"missing source");
    var copy=graph.GetFactory(UhdmObjectType.FuncCall).Single(x=>x.Name=="__copy_new__");
    AssertEq(copy.GetFieldList("Tf_call_args").Single().Name,"a");
    var invalid=SyntaxTree.FromText(source.Replace("self()","self(1)",StringComparison.Ordinal));
    var bad=UhdmElaborator.ElaborateResult([invalid],new ElaborationOptions {TopModule="t"});
    AssertTrue(!bad.TryGetValue(out _,out var why) &&
        why?.Message.Contains("VFE_PROCESS_SELF",StringComparison.Ordinal)==true,"accepted argument to self");
});

RunTest("bit_constraints_preserve_controls_and_reject_impure_terms", () =>
{
    const string source="""
        class C;
          rand bit [7:0] x;
          constraint c { $countbits(x,'0)==5; }
        endclass
        module t; C c; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "countbits control");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single();
    var rule=cls.GetFieldList("Constraints").Single();
    AssertEq(rule.GetFieldList("Attributes").Single().Name,"vfe.bit_predicate.1");
    var call=rule.GetFieldList("Constraint_items").Single().GetFieldList("Operands")[0];
    AssertEq(call.Name,"$countbits");
    var args=call.GetFieldList("Tf_call_args");
    AssertEq(args.Count,2);
    AssertEq(args[1].GetFieldString("VpiValue"),"BIN:0");
    foreach (string invalid in new[]{"$countbits(x,'x)","$countbits(x)","$countones(x,x)","$countones($urandom())","$countones(missing)"})
    {
        var tree=SyntaxTree.FromText(source.Replace("$countbits(x,'0)",invalid,StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([tree],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var why) &&
            why?.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT",StringComparison.Ordinal)==true,"accepted "+invalid);
    }
});

RunTest("scoped_static_members_keep_declaration_identity", () =>
{
    const string source="""
        module t;
          class C;
            static int value;
            static function void clear(); value=0; endfunction
            static function int read(); return value; endfunction
          endclass
          initial begin
            C::clear();
            C::value=42;
            if(C::read()!=42) $stop;
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "static scope");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single();
    foreach (var name in new[]{"clear","read"})
    {
        var method=cls.GetFieldList("Task_funcs").Single(x=>x.Name==name);
        var call=graph.GetFactory(UhdmObjectType.FuncCall).Single(x=>x.Name=="C::"+name);
        AssertTrue(ReferenceEquals(method,call.GetFieldRef("Function")),"static "+name);
    }
    var field=cls.GetFieldList("Variables").Single();
    var usage=graph.GetFactory(UhdmObjectType.RefObj).Single(x=>x.Name=="C::value");
    AssertTrue(ReferenceEquals(field,usage.GetFieldRef("Actual_group")),"static write");
    var invalid=SyntaxTree.FromText(source.Replace("static int value","int value",StringComparison.Ordinal));
    var bad=UhdmElaborator.ElaborateResult([invalid],new ElaborationOptions {TopModule="t"});
    AssertTrue(!bad.TryGetValue(out _,out var reason) &&
        reason?.Message.Contains("VFE_INSTANCE_REQUIRED",StringComparison.Ordinal)==true,"instance write");
});

RunTest("soft_scalar_constraints_preserve_priority_and_hardness", () =>
{
    const string source="""
        class C;
          rand bit [7:0] a;
          constraint first { soft a==8'd10; }
          constraint second { a>3; }
          constraint third { soft a inside {[5:8]}; }
        endclass
        module t; C c; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "soft preference");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var rules=graph.GetFactory(UhdmObjectType.ClassDefn).Single().GetFieldList("Constraints");
    AssertEq(rules.Count,3);
    string[] names=["first","second","third"];
    for(int i=0;i<3;i++)
    {
        AssertEq(rules[i].Name,names[i]);
        var tag=rules[i].GetFieldList("Attributes").Single();
        AssertEq(tag.Name,i==1 ? "vfe.hard_intervals.1" : "vfe.soft_intervals.4");
        AssertEq(rules[i].GetFieldList("Constraint_items").Count,1);
    }
    foreach (string coupled in new[]{"a++","a==8'hx","a<other"})
    {
        var invalid=SyntaxTree.FromText(source.Replace("a==8'd10",coupled,StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([invalid],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var reason) &&
            reason?.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT",StringComparison.Ordinal)==true,
            "unsupported preference accepted "+coupled);
    }
    foreach (string coupled in new[]{"a==3 && a>1","a==3; a>1"}) AssertGeneral(source.Replace("a==8'd10",coupled,StringComparison.Ordinal),coupled);
});

RunTest("dynamic_class_rows_preserve_both_dimensions", () =>
{
    const string source="class Grid; logic [7:0] grid[][]; endclass module t; Grid g; endmodule";
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "dynamic rows");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var node=graph.GetFactory(UhdmObjectType.ClassDefn).Single().GetFieldList("Variables").Single();
    for (int i=0;i<2;i++)
    {
        AssertEq(node.ObjectType,UhdmObjectType.ArrayVar);
        AssertEq(node.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiDynamicArray);
        AssertEq(node.GetFieldList("Ranges").Count,0);
        node=node.GetFieldList("Variables").Single();
    }
    AssertEq(node.ObjectType,UhdmObjectType.LogicVar);
    AssertEq(node.GetFieldInt("VpiSize"),8L);
    foreach (string unsupported in new[]{"[][$:3]"})
    {
        var invalid=SyntaxTree.FromText(source.Replace("[][]",unsupported,StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([invalid],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var reason) &&
            reason?.Message.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE",StringComparison.Ordinal)==true,"lost "+unsupported);
    }
});

RunTest("scope_each_requires_matching_array_and_binder", () =>
{
    const string source="""
        module t;
          bit [7:0] q[$], other[$];
          initial begin
            if (!std::randomize(q)) $stop;
            if (!std::randomize(q) with { foreach(q[i]) q[i]>8'hA0 && q[i]<8'hF0; }) $stop;
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "whole draw");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var draws=graph.GetFactory(UhdmObjectType.MethodFuncCall).Where(x=>x.Name=="vfe.std.randomize.1").ToArray();
    AssertEq(draws.Length,2);
    var call=draws.Single(x=>x.GetFieldRef("With")!=null);
    var target=call.GetFieldRef("Prefix")!.GetFieldRef("Actual_group");
    AssertTrue(target?.Name=="q","destination not bound");
    var terms=call.GetFieldRef("With")!.GetFieldList("Constraint_items");
    AssertEq(terms.Count,2);
    foreach (var term in terms)
    {
        var each=term.GetFieldList("Operands")[0];
        AssertEq(each.Name,"vfe.array.each");
        AssertTrue(ReferenceEquals(target,each.GetFieldList("Tf_call_args").Single().GetFieldRef("Actual_group")),
            "lost queue identity");
    }
    foreach (string legal in new[]{"other[i]","q[0]","q[i+1]"})
    {
        var tree=SyntaxTree.FromText(source.Replace("q[i]<",legal+"<",StringComparison.Ordinal));
        var made=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree],new ElaborationOptions {TopModule="t"}).Database.ToPackedBytes());
        AssertEq(made.GetFactory(UhdmObjectType.MethodFuncCall).Count(x=>x.Name=="vfe.std.general.1"),1);
    }
    foreach (string wrong in new[]{"q[j]"})
    {
        var invalid=SyntaxTree.FromText(source.Replace("q[i]<",wrong+"<",StringComparison.Ordinal));
        var bad=UhdmElaborator.ElaborateResult([invalid],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var reason) &&
            reason?.Message.Contains("VFE_UNSUPPORTED_SCOPE_RANDOMIZE",StringComparison.Ordinal)==true,"accepted "+wrong);
    }
});

RunTest("cyclic_enum_relations_preserve_declaration_and_order", () =>
{
    const string source="""
        typedef enum bit [2:0] { LOW=1, MID=3, HIGH=7 } Code;
        class Item;
          randc Code c;
          constraint legal { c>=MID; c<HIGH; }
        endclass
        module t; Item obj; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "ordered enum");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single();
    var variable=cls.GetFieldList("Variables").Single();
    AssertEq(variable.GetFieldInt("VpiRandType"),3L);
    var labels=variable.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldList("Enum_consts");
    var ops=cls.GetFieldList("Constraints").Single().GetFieldList("Constraint_items");
    AssertEq(ops.Count,2);
    AssertEq(ops[0].GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiGeOp);
    AssertEq(ops[1].GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiLtOp);
    for (int i=0;i<2;i++)
        AssertTrue(ReferenceEquals(labels[i+1],ops[i].GetFieldList("Operands")[1].GetFieldRef("Actual_group")),
            "enum predicate lost declaration identity");
});

RunTest("based_bounds_enum_identity_and_hook_dispatch", () =>
{
    const string source="""
        typedef enum int {OFF=0,ON=7} Level;
        class Item;
          rand Level level;
          rand bit [7:0] value;
          function void pre_randomize(); endfunction
          function void post_randomize(); endfunction
          function void other(); endfunction
        endclass
        module t;
          Item obj;
          initial begin
            obj=new;
            if (!obj.randomize() with {level==ON;}) $stop;
            if (!obj.randomize() with {value==8'h8_0;}) $stop;
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "typed bounds");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var methods=graph.GetFactory(UhdmObjectType.ClassDefn).Single().GetFieldList("Task_funcs");
    AssertEq(methods.Count,3);
    foreach (var method in methods) AssertEq(method.GetFieldBool("VpiVirtual"),method.Name!="other");
    var label=graph.GetFactory(UhdmObjectType.EnumConst).Single(c=>c.Name=="ON");
    var reference=graph.GetFactory(UhdmObjectType.RefObj).Single(r=>r.Name=="ON");
    AssertTrue(ReferenceEquals(label,reference.GetFieldRef("Actual_group")),"enum lost declaration identity");
    foreach (var bad in new[]{source.Replace("pre_randomize()","pre_randomize(int a)"),
        source.Replace("function void post","static function void post"),
        source.Replace("8'h8_0","8'hxx")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var why) && (why!.Message.Contains("VFE_INVALID_RANDOM_HOOK") ||
            why.Message.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT")),"invalid callback or bound accepted");
    }
});

RunTest("production_dispatch_join_and_local_return", () =>
{
    const string source="""
        module t;
          int x;
          initial begin
            randsequence(main)
              main: case(x) default: skip; 1,2: joiner; endcase;
              skip: {if (x) return; x++;};
              joiner: rand join (0.25) a b;
              a: {x=1;} {x=2;};
              b: {x=3;} {x=4;};
            endsequence
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "production dispatch");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var cases=graph.GetFactory(UhdmObjectType.CaseStmt);
    var dispatch=cases.Single(n=>n.GetFieldInt("VpiRandType")!=2);
    var items=dispatch.GetFieldList("Case_items");
    AssertEq(items.Count,2);
    AssertEq(items[0].GetFieldList("VpiExprs").Count,2);
    AssertEq(items[1].GetFieldList("VpiExprs").Count,0);
    AssertEq(graph.GetFactory(UhdmObjectType.BreakStmt).Count(),1);
    AssertEq(graph.GetFactory(UhdmObjectType.Repeat).Count(),1);
    foreach (string bad in new[]{source.Replace("0.25","1.5"),source.Replace("0.25","x"),
        source.Replace("a b;","a b a;"),source.Replace("1,2:","default:"),
        source.Replace("x=1;","return;"),source.Replace("{x=1;}","{x=1;} {x++;} {x++;} {x++;} {x++;} {x++;}")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED_RANDSEQUENCE"),
            "unsupported join or ambiguous dispatch accepted");
    }
});

RunTest("weighted_statement_and_production_bindings", () =>
{
    const string source="""
        module t;
          int hits;
          function automatic int choose();
            int value;
            value=0;
            randcase
              0: ;
              1: value=42;
            endcase
            return value;
          endfunction
          initial begin
            if (choose()!=42) $stop;
            randsequence(main)
              main: bump bump(4);
              void bump(int n=1): { hits+=n; };
            endsequence
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "weighted case");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(graph.GetFactory(UhdmObjectType.FuncCall).Any(c=>c.Name=="choose"),"constant folder discarded choice");
    var weighted=graph.GetFactory(UhdmObjectType.CaseStmt).Single();
    AssertEq(weighted.GetFieldInt("VpiRandType"),2L);
    var items=weighted.GetFieldList("Case_items");
    AssertEq(items.Count,2);
    AssertEq(items[0].GetFieldRef("Stmt")!.ObjectType,UhdmObjectType.NullStmt);
    AssertEq(items[1].GetFieldRef("Stmt")!.ObjectType,UhdmObjectType.Assignment);
    foreach (var bad in new[]{source.Replace("int n=1","int n"),source.Replace("bump(4)","bump(4,5)"),
        source.Replace("int n=1","output int n=1"),source.Replace("main: bump","main: main")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED_RANDSEQUENCE"),
            "invalid production ports or recursive expansion accepted");
    }
});

RunTest("package_sequence_shapes_and_membership", () =>
{
    const string source="""
        package defs;
          typedef int Seq[$];
          typedef Seq Alias;
          typedef int Fixed[4];
          typedef int Dynamic[];
          class Packet;
            Alias q;
            Fixed f;
            Dynamic d;
          endclass
        endpackage
        module t;
          import defs::*;
          Packet p;
          initial begin
            automatic Alias a='{13,17};
            int x;
            if (x inside {p.q}) $stop;
            if (x inside {a}) $stop;
            if (x inside {p.f}) $stop;
            if (x inside {p.d}) $stop;
            if (x inside {13}) $stop;
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "package sequence");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(graph.GetFactory(UhdmObjectType.ClassDefn).Single().Name,"defs::Packet");
    var arrays=graph.GetFactory(UhdmObjectType.ArrayVar).ToDictionary(a=>a.Name);
    AssertEq(arrays.Count,4);
    AssertEq(arrays["q"].GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiQueueArray);
    AssertEq(arrays["a"].GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiQueueArray);
    AssertEq(arrays["d"].GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiDynamicArray);
    AssertEq(arrays["f"].GetFieldList("Ranges").Count,1);
    var ops=graph.GetFactory(UhdmObjectType.Operation);
    AssertEq(ops.Count(o=>o.GetFieldInt("VpiOpType")==UhdmVpi.VpiInsideOp),4);
    AssertEq(ops.Count(o=>o.GetFieldInt("VpiOpType")==UhdmVpi.VpiWildEqOp),1);
    var multiAlias=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("Seq[$]","Seq[2][2]"))],new ElaborationOptions {TopModule="t"});
    AssertTrue(multiAlias.TryGetValue(out var maDb,out var maErr),maErr?.Message ?? "multi alias");
    var maA=UhdmDatabase.Load(maDb!.ToPackedBytes()).GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="a");
    AssertEq(maA.GetFieldList("Attributes").Count(a=>a.Name=="vfe.fixed_axis.1"),2);
    foreach (string bad in new[]{"[$:5]","[0]","[missing]","[$][2]"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("Seq[$]","Seq"+bad))],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE"),
            "missing package array shape diagnostic");
    }
});

RunTest("string_state_and_implicit_call", () =>
{
    const string source="""
        typedef string State;
        class Stream;
          rand int x;
          function void check();
            automatic State checkpoint;
            make;
            checkpoint=get_randstate();
            set_randstate(checkpoint);
          endfunction
          function void make(); x=1; endfunction
        endclass
        module t; string text; int ordinary; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "string state");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    foreach (var name in new[]{"text","checkpoint"})
    {
        var variable=graph.GetFactory(UhdmObjectType.StringVar).Single(v=>v.Name==name);
        AssertEq(variable.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.ObjectType,UhdmObjectType.StringTypespec);
    }
    AssertTrue(graph.GetFactory(UhdmObjectType.TaskCall).Any(x=>x.Name=="make"),"dropped forward call");
    var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("make;","absent;"))],
        new ElaborationOptions {TopModule="t"});
    AssertTrue(!invalid.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNRESOLVED_PROCEDURE"),
        "unresolved bare procedure must not become a null statement");
});

RunTest("class_alias_array_and_queue_assignment", () =>
{
    const string source="""
        class Cell; int value; endclass
        typedef Cell Slot;
        typedef Slot List_t[4];
        class Wrapper; Cell data[$]; endclass
        module t;
          initial begin
            automatic Cell c=new;
            automatic Wrapper w=new;
            automatic Cell queue[$]={c};
            List_t list;
            w.data={c};
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "class alias");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var array=graph.GetFactory(UhdmObjectType.ArrayVar).Single(a=>a.Name=="list");
    AssertEq(array.GetFieldList("Ranges").Count,1);
    var element=array.GetFieldList("Variables").Single();
    var type=element.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
    AssertEq(type.GetFieldRef("Class_defn")!.Name,"Cell");
    var constructors=graph.GetFactory(UhdmObjectType.Operation)
        .Where(x=>x.GetFieldInt("VpiOpType")==UhdmVpi.VpiConcatOp).ToArray();
    AssertEq(constructors.Length,2);
    foreach (var op in constructors) AssertEq(op.GetFieldList("Operands").Single().Name,"c");
    var twoDimAlias=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("List_t list;","List_t list[2];"))],new ElaborationOptions {TopModule="t"});
    AssertTrue(twoDimAlias.TryGetValue(out var tdDb,out var tdErr),tdErr?.Message ?? "two-dim class alias");
    var tdList=UhdmDatabase.Load(tdDb!.ToPackedBytes()).GetFactory(UhdmObjectType.ArrayVar).Single(a=>a.Name=="list");
    AssertEq(tdList.GetFieldList("Ranges").Count,1);
    AssertEq(tdList.GetFieldList("Ranges").Single().GetFieldRef("Right_expr")!.GetFieldString("VpiValue"),"UINT:7");
    AssertEq(tdList.GetFieldList("Attributes").Count(a=>a.Name=="vfe.fixed_axis.1"),2);
    foreach (string bad in new[]{source.Replace("List_t[4]","List_t[missing]"),
        source.Replace("List_t[4]","List_t[0]")})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE"),
            "lost alias shape diagnostic");
    }
});

RunTest("class_method_receiver_independent_local_lifetime", () =>
{
    const string source="""
        class C;
          static function void f();
            int scratch[int];
            static int saved;
          endfunction
          function void g();
            static int tab[int];
            int n=0;
          endfunction
        endclass
        module t; C v; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "local lifetime");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var methods=graph.GetFactory(UhdmObjectType.ClassDefn).Single().GetFieldList("Task_funcs");
    foreach (var (method,variable,fresh) in new[]{("f","scratch",true),("f","saved",false),
        ("g","tab",false),("g","n",true)})
    {
        var function=methods.Single(m=>m.Name==method);
        var local=function.GetFieldList("Variables").Single(v=>v.Name==variable);
        AssertEq(function.GetFieldBool("VpiAutomatic"),method=="g");
        AssertEq(local.GetFieldBool("VpiAutomatic"),fresh);
    }
});

RunTest("iterator_fold_graph_and_negative_controls", () =>
{
    const string source="""
        class C;
          rand int data[4];
          constraint c {
            foreach(data[i]) data[i] inside {[0:i*3]};
            data.sum() with (item.index + item) >= -6;
          }
        endclass
        module t; C v; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "fold");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var calls=graph.GetFactory(UhdmObjectType.SysFuncCall);
    var op=calls.Single(c=>c.Name=="vfe.array.index.sum").GetFieldList("Tf_call_args")[1];
    AssertEq(op.GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiAddOp);
    AssertEq(op.GetFieldList("Operands")[0].Name,"item.index");
    AssertEq(op.GetFieldList("Operands")[1].Name,"item");
    AssertEq(calls.Single(c=>c.Name=="vfe.array.each_scaled").GetFieldList("Tf_call_args")[0].Name,"data");
    foreach (var wrong in new[]{"outer.index","item.unknown","other"})
    {
        var invalid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("item.index",wrong))],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!invalid.TryGetValue(out _,out var why) &&
            why!.Message.Contains("VFE_UNSUPPORTED"),"accepted free iterator reference "+wrong);
    }
});

RunTest("map_patterns_and_mixed_keys", () =>
{
    const string source="""
        class C;
          rand int m[string][bit [7:0]];
          rand int cols[int];
          rand int rows[string][2];
          constraint c {
            m["a"][8'd1] inside {3,5};
            cols[2] + cols[10] == 3;
            rows["b"][1] == 8;
          }
          function new();
            m='{"a":'{8'd1:4,8'd2:7}};
            cols='{2:8,10:20};
            rows["b"][0]=1;
          endfunction
        endclass
        module t; C v; endmodule
        """;
    var good=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(good.TryGetValue(out var db,out var why),why?.Message ?? "typed pattern");
    var graph=UhdmDatabase.Load(db!.ToPackedBytes());
    var patterns=graph.GetFactory(UhdmObjectType.Operation)
        .Where(x=>x.GetFieldInt("VpiOpType")==UhdmVpi.VpiAssignmentPatternOp).ToArray();
    AssertEq(patterns.Length,2);
    foreach (var pattern in patterns) AssertEq(pattern.GetFieldList("Operands").Count,4);
    var pair=graph.GetFactory(UhdmObjectType.SysFuncCall).Single(x=>x.Name=="vfe.array.key_sum");
    AssertEq(pair.GetFieldList("Tf_call_args").Count,4);
    AssertTrue(graph.GetFactory(UhdmObjectType.MethodFuncCall).Any(c=>c.Name=="exists"),"missing sibling test");
    foreach (string bad in new[]{source.Replace("8'd2:7","8'd1:7"),
        source.Replace("10:20","2:20"),source.Replace("[0]=1","[2]=1"),
        source.Replace("8'd1:4","8'hxx:4"),source.Replace("[0]=1","[0]<=1")})
    {
        var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!result.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_"),
            "accepted malformed map "+bad);
    }
});

RunTest("wide_associative_reject_incomplete_or_unknown_keys", () =>
{
    // A flattened tuple cannot answer a query about an outer row.
    const string source="""
        class C;
          rand bit [7:0] m[bit [64:0]][bit [128:0]];
          constraint c { m[65'd1][129'd1]==8'd3; }
          function void init(); m[65'd1][129'd1]=0; endfunction
        endclass
        module t; C v; endmodule
        """;
    foreach (string broken in new[]{
        source.Replace("m[65'd1][129'd1]=0","m[65'd1]=0"),
        source.Replace("m[65'd1][129'd1]=0","if (m.size()) $stop"),
        source.Replace("m[65'd1][129'd1]=0","m[1][129'd1]=0"),
        source.Replace("129'd1","129'hx"),
        source.Replace("8'd3","8'hxz")})
    {
        var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(broken)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!result.TryGetValue(out _,out var error) &&
            (error!.Message.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE") ||
             error.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT")),"lost shape diagnostic for "+broken);
    }
});

RunTest("typed_associative_key_and_cursor", () =>
{
    const string source="""
        typedef enum {RED,GREEN} color_t;
        class Palette;
          bit [7:0] colors[color_t];
          function void walk(); foreach(colors[i]) colors[i]=4; endfunction
        endclass
        module t; Palette p; endmodule
        """;
    foreach (var (key,kind) in new[]{("color_t",UhdmObjectType.EnumTypespec),
        ("int",UhdmObjectType.IntTypespec),("string",UhdmObjectType.StringTypespec)})
    {
        var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("[color_t]","["+key+"]"))],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? key);
        var graph=UhdmDatabase.Load(db!.ToPackedBytes());
        var map=graph.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="colors");
        AssertEq(map.GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiAssocArray);
        AssertEq(map.GetFieldList("Ranges").Count,0);
        var ts=map.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
        AssertEq(ts.GetFieldRef("Index_typespec")!.GetFieldRef("Actual_typespec")!.ObjectType,kind);
        AssertEq(ts.GetFieldRef("Elem_typespec")!.GetFieldRef("Actual_typespec")!.ObjectType,UhdmObjectType.BitTypespec);
        var calls=graph.GetFactory(UhdmObjectType.MethodFuncCall);
        var first=calls.Single(c=>c.Name=="first").GetFieldList("Tf_call_args").Single().GetFieldRef("Actual_group");
        var next=calls.Single(c=>c.Name=="next").GetFieldList("Tf_call_args").Single().GetFieldRef("Actual_group");
        AssertTrue(first!=null && ReferenceEquals(first,next),"lost cursor identity");
        AssertTrue(ReferenceEquals(first!.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec"),
            ts.GetFieldRef("Index_typespec")!.GetFieldRef("Actual_typespec")),"cursor type changed");
    }
});

RunTest("reject_unresolved_array_dimensions", () =>
{
    // A typedef in the subscript denotes an associative key, not [0:0].
    // Distinguish a real singleton from unknowns.
    const string source="""
        typedef enum {RED, GREEN, BLUE} color_t;
        class Colors;
          rand bit [7:0] colors[color_t];
          constraint green_c { foreach(colors[i]) colors[i] == 4; }
        endclass
        module t; Colors v; endmodule
        """;
    foreach (var key in new[]{"missing","0","real","int][int","bit [unknown:0]"})
    {
        var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("[color_t]","["+key+"]"))],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!result.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE")
            && error.Message.Contains("colors"),"accepted array key "+key);
    }
    foreach (var key in new[]{"1","0:0"})
    {
        var valid=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("[color_t]","["+key+"]"))],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(valid.TryGetValue(out _,out var error),error?.Message ?? "real singleton");
    }
});

RunTest("sequence_projection_and_shape", () =>
{
    const string source="""
        class Pool;
          rand int values[];
          rand int fifo[$];
          rand int sum;
          rand int index;
          rand int selected;
          constraint total { sum == values.sum(); }
          constraint length { values.size() == 4; }
          constraint bounds { foreach(values[i]) values[i] inside {[1:17]}; }
          constraint pick { selected == fifo[index]; }
          constraint order_c { solve index before selected; }
          function new(); fifo = '{4{0}}; endfunction
        endclass
        module t;
          bit [3:0] packed_value;
          initial packed_value = {4{1'b1}};
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "sequence graph");
    var g=UhdmDatabase.Load(db!.ToPackedBytes());
    var pool=g.GetFactory(UhdmObjectType.ClassDefn).Single();
    var fields=pool.GetFieldList("Variables").Where(f=>f.ObjectType==UhdmObjectType.ArrayVar).ToArray();
    AssertEq(fields.Length,2);
    foreach (var f in fields) AssertEq(f.GetFieldList("Attributes").Single().Name,"vfe.unbounded_sequence.1");
    var selectors=pool.GetFieldList("Constraints").Select(c=>
        c.GetFieldList("Constraint_items").Single().GetFieldList("Operands")).ToArray();
    AssertEq(string.Join(",",selectors.Select(pair=>pair[0].Name)),
        "vfe.array.sum,vfe.array.size,vfe.array.each,vfe.array.select,vfe.array.before");
    AssertEq(selectors[0][1].Name,"sum");
    AssertEq(selectors[3][0].GetFieldList("Tf_call_args")[1].Name,"index");
    AssertEq(selectors[3][1].Name,"selected");
    AssertEq(selectors[4][1].Name,"selected");
    var reps=g.GetFactory(UhdmObjectType.Operation).Where(o=>o.GetFieldInt("VpiOpType")==UhdmVpi.VpiMultiConcatOp).ToArray();
    AssertEq(reps.Length,2);
    AssertEq(reps.SelectMany(o=>o.GetFieldList("Attributes")).Single().Name,"vfe.pattern.repeat_one");
    foreach (var (before,after) in new[]{("fifo[$]","fifo[$:2]"),("values[i] inside","values[k] inside"),
        ("values.sum()","values.sum(2)"),("values.size()","values.size(1)"),("fifo[index]","fifo[missing]")})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace(before,after))],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED"),after);
    }
    foreach (var (before,after) in new[]{("values[i] inside","values[index] inside"),("fifo[index]","fifo[index+1]")})
        AssertGeneral(source.Replace(before,after),after);
});

RunTest("packed_weighted_distributions", () =>
{
    const string source="""
        module t;
          class Weighted;
            rand int value;
            int count;
            constraint bins_c { value dist {[-3:1] :/ count, 5 := 2}; }
          endclass
          class Select;
            rand bit mode;
            rand bit [7:0] x;
            constraint c { if (mode) x dist {0:=1, 255:=3}; else x dist {0:=3, 255:=1}; }
          endclass
          class Bulk;
            bit enable;
            rand bit [7:0] values[3];
            rand int low, high;
            constraint limits { low inside {[1:10]}; high inside {[5:12]}; }
            constraint dist_c { foreach(values[k]) enable -> values[k] dist {0:=1,[1:7]:/2}; }
          endclass
          Bulk b;
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "module distributions");
    var g=UhdmDatabase.Load(db!.ToPackedBytes());
    var classes=g.GetFactory(UhdmObjectType.ClassDefn).ToDictionary(c=>c.Name);
    var bulk=classes["t::Bulk"];
    AssertEq(bulk.Parent!.Name,"t");
    AssertTrue(g.GetFactory(UhdmObjectType.ClassVar).Single(c=>c.Name=="b").GetFieldRef("Typespec")!
        .GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")==bulk,"module class lost");
    var rules=bulk.GetFieldList("Constraints");
    AssertEq(rules[0].GetFieldList("Constraint_items").Count,2);
    AssertEq(rules[1].GetFieldList("Attributes").Single().Name,"vfe.dist.4");
    var range=rules[1].GetFieldList("Constraint_items")[1];
    AssertEq(range.Name,"vfe.dist.foreach.range");
    AssertEq(range.GetFieldList("Tf_call_args")[4].Name,"enable");
    var weighted=classes["t::Weighted"].GetFieldList("Constraints").Single().GetFieldList("Constraint_items")[0];
    AssertEq(weighted.Name,"vfe.dist.range");
    AssertEq(weighted.GetFieldList("Tf_call_args")[1].GetFieldString("VpiValue"),"INT:-3");
    AssertEq(weighted.GetFieldList("Tf_call_args")[3].Name,"count");
    var conditional=classes["t::Select"].GetFieldList("Constraints").Single();
    AssertEq(conditional.GetFieldList("Attributes").Single().Name,"vfe.dist.3");
    var args=conditional.GetFieldList("Constraint_items")[1].GetFieldList("Tf_call_args");
    AssertEq(args[3].GetFieldString("VpiValue"),"INT:3");
    AssertEq(args[4].Name,"mode");
    AssertEq(args[5].GetFieldString("VpiValue"),"INT:1");
    foreach (var (before,after) in new[]{("values[k] dist","values[j] dist"),(":/2",":/missing"),("5 := 2","1'bx := 2")})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace(before,after))],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT"),after);
    }
    foreach (var (before,after) in new[]{(":/2",":/k"),("5 := 2","1 := 2"),("255:=1","254:=1"),("[5:12]","[12:5]"),("0:=1,[1:7]","0:=1,[1:2'd7]")})
        AssertGeneral(source.Replace(before,after),after);
});

RunTest("module_class_identity_across_instances", () =>
{
    const string source="""
        class Base; int outsider; endclass
        module child;
          class Base; int holder; endclass
          class Local extends Base; rand int value; endclass
          Local obj;
        endmodule
        module t; child a(); child b(); endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "module classes");
    var g=UhdmDatabase.Load(db!.ToPackedBytes());
    var classes=g.GetFactory(UhdmObjectType.ClassDefn).ToDictionary(c=>c.Name);
    AssertEq(classes.Count,5);
    foreach (var instance in new[]{"t.a","t.b"})
    {
        var derived=classes[instance+"::Local"];
        var actual=derived.GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!.GetFieldRef("Actual_typespec")!;
        AssertTrue(actual.GetFieldRef("Class_defn")==classes[instance+"::Base"],"incorrect inherited identity");
    }
});

RunTest("unsigned_state_bound_operands", () =>
{
    const string source="""
        class Packet;
          rand int unsigned key;
          int size;
          constraint upper { key<size; }
        endclass
        class Helper;
          static function int choose(Packet p,int cap);
            return p.randomize() with {key<=cap; key>1; size%key==0;};
          endfunction
        endclass
        module t;
          initial begin
            typedef Packet pkt_t;
            automatic pkt_t value=new;
            if (!Helper::choose(value,7)) $stop;
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "unsigned bounds");
    var g=UhdmDatabase.Load(db!.ToPackedBytes());
    var packet=g.GetFactory(UhdmObjectType.ClassDefn).Single(v=>v.Name=="Packet");
    var fields=packet.GetFieldList("Variables");
    AssertTrue(!fields.Single(f=>f.Name=="key").GetFieldBool("VpiSigned") &&
        fields.Single(f=>f.Name=="size").GetFieldBool("VpiSigned"),"different int signing");
    var variable=g.GetFactory(UhdmObjectType.ClassVar).Single(f=>f.Name=="value");
    AssertTrue(variable.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")==packet,
        "block typedef lost class identity");
    var rule=packet.GetFieldList("Constraints").Single();
    AssertEq(rule.GetFieldList("Attributes").Single().Name,"vfe.unsigned_bounds.1");
    var args=g.GetFactory(UhdmObjectType.MethodFuncCall).Single(c=>c.Name=="randomize")
        .GetFieldRef("With")!.GetFieldList("Constraint_items");
    AssertEq(args.Count,3);
    AssertEq(args[0].GetFieldList("Operands")[1].GetFieldRef("Actual_group")!.ObjectType,UhdmObjectType.IoDecl);
    var div=args[2].GetFieldList("Operands")[0];
    AssertEq(div.GetFieldInt("VpiOpType"),UhdmVpi.VpiModOp);
    AssertEq(string.Join(",",div.GetFieldList("Operands").Select(v=>v.Name)),"size,key");
    foreach (var edit in new[]{"size%missing==0","size%key++==0"})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source.Replace("size%key==0",edit))],
            new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED"),edit);
    }
    foreach (var edit in new[]{"size%key==1","size/(key+1)==0","soft size%key==0"}) AssertGeneral(source.Replace("size%key==0",edit),edit);
});

RunTest("ordered_distribution_factors", () =>
{
    const string source="""
        class Window;
          rand int size,key,tail;
          rand bit valid;
          rand int a[2];
          constraint z {}
          constraint order { solve size before key; }
          constraint bounds { size dist { [1:3] :/ 6, 4 := 2, 4 }; size>=key; key>0 && key<5; }
          constraint flag { if (key>2) valid=='1; else valid=='0; }
          constraint leaf { soft tail; disable soft tail; tail<=size; }
          constraint all { foreach(a[k]) a[k] inside {3,6}; unique { a[0],a[1] }; }
        endclass
        module t; Window w; int ok;
          initial begin
            automatic bit valid=1;
            ok=w.randomize() with {valid==local::valid;key==3;};
            assert(w.randomize && w.randomize);
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "ordered distribution");
    var g=UhdmDatabase.Load(db!.ToPackedBytes());
    var calls=g.GetFactory(UhdmObjectType.MethodFuncCall).Where(c=>c.Name=="randomize").ToArray();
    AssertEq(calls.Length,3);
    var pin=calls.Single(c=>c.GetFieldRef("With")!=null).GetFieldRef("With")!;
    var term=pin.GetFieldList("Constraint_items")[0].GetFieldList("Operands");
    AssertTrue(term[0].GetFieldRef("Actual_group")==null &&
        term[1].GetFieldRef("Actual_group")?.Name=="valid","pin must capture the local bit");
    var order=g.GetFactory(UhdmObjectType.ConstraintOrdering).Single();
    AssertEq(order.GetFieldList("Solve_befores").Single().Name,"size");
    AssertEq(order.GetFieldList("Solve_afters").Single().Name,"key");
    var dist=g.GetFactory(UhdmObjectType.Distribution).Single();
    var parts=dist.GetFieldList("Dist_items");
    AssertEq(string.Join(",",parts.Select(p=>p.GetFieldInt("VpiDistType"))),"2,1,1");
    AssertEq(string.Join(",",parts.Select(p=>p.GetFieldRef("Weight")!.GetFieldString("VpiValue"))),"INT:6,INT:2,INT:1");
    AssertEq(g.GetFactory(UhdmObjectType.SoftDisable).Single().GetFieldRef("Expr")!.Name,"tail");
    AssertEq(g.GetFactory(UhdmObjectType.ConstrIfElse).Count,1);
    foreach (var broken in new[]{source.Replace("disable soft tail","disable soft key"),
        source.Replace("a[k] inside","a[other] inside"),source.Replace(":/ 6",":/ bogus")})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(broken)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED"),broken);
    }
});

RunTest("scoped_predicate_instances", () =>
{
    const string source="""
        localparam int KEY=43;
        class Root;
          int q[$]={1,2};
          rand int x;
          function int read(); return x; endfunction
        endclass
        class A extends Root;
          rand enum { FIRST, SECOND } tag;
        endclass
        class B extends Root;
          A a=new;
          rand enum { SECOND, FIRST } tag;
          function void check();
            int ok;
            ok=a.randomize() with { read()==local::read(); };
            ok=a.randomize() with { tag==SECOND; };
            ok=a.randomize() with { x==KEY; };
            ok=a.randomize() with { foreach(q[i]) x==i; };
          endfunction
        endclass
        module t; B b; endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "scoped");
    var g=UhdmDatabase.Load(db!.ToPackedBytes());
    var rules=g.GetFactory(UhdmObjectType.MethodFuncCall).Where(c=>c.Name=="randomize")
        .Select(c=>c.GetFieldRef("With")!.GetFieldList("Constraint_items").Single()).ToArray();
    AssertEq(rules.Length,4);
    var sides=rules[0].GetFieldList("Operands");
    var left=sides[0].GetFieldList("Path_elems");
    var right=sides[1].GetFieldList("Path_elems");
    AssertEq(left[0].GetFieldRef("Actual_group")!.Name,"A");
    AssertEq(right[0].GetFieldRef("Actual_group")!.Name,"B");
    AssertTrue(left[1].GetFieldRef("Function")!=null &&
        left[1].GetFieldRef("Function")==right[1].GetFieldRef("Function"),"same inherited getter");
    var label=rules[1].GetFieldList("Operands")[1].GetFieldList("Path_elems")[1].GetFieldRef("Actual_group");
    AssertTrue(label?.Name=="SECOND" && label.GetFieldString("VpiValue").EndsWith(":1"),"receiver enum lookup");
    AssertEq(rules[2].GetFieldList("Operands")[1].GetFieldString("VpiValue"),"INT:43");
    AssertEq(rules[3].ObjectType,UhdmObjectType.ConstrForeach);
    var queue=g.GetFactory(UhdmObjectType.ArrayVar).Single(v=>v.Name=="q");
    AssertEq(queue.GetFieldRef("Expr")!.GetFieldList("Operands").Count,2);
    foreach (var mutant in new[] {source.Replace("local::read","local::missing"),
             source.Replace("x==i;","x==j;"),source.Replace("{1,2}","{1,unknown}")})
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(mutant)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED"),mutant);
    }
});

RunTest("caller_scope_inherited_identity", () =>
{
    var tree=SyntaxTree.FromText("""
        class B; int limit; endclass
        class R extends B; rand int x; endclass
        class C extends B;
          R r;
          function void run();
            if (!r.randomize() with { x==local::limit; }) $stop;
            if (!r.randomize() with { x==limit; }) $stop;
          endfunction
        endclass
        module t; C c; endmodule
        """);
    var result=UhdmElaborator.ElaborateResult([tree],new ElaborationOptions { TopModule="t" });
    AssertTrue(result.TryGetValue(out var db,out var error),error?.Message ?? "inherited scope");
    var g=UhdmDatabase.Load(db!.ToPackedBytes());
    var limit=g.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="B").GetFieldList("Variables").Single();
    var rhs=g.GetFactory(UhdmObjectType.MethodFuncCall).Select(c=>c.GetFieldRef("With")!
        .GetFieldList("Constraint_items").Single().GetFieldList("Operands")[1]).ToArray();
    AssertEq(rhs.Length,2);
    AssertEq(rhs[0].GetFieldRef("Actual_group"),limit);
    AssertTrue(rhs[1].GetFieldRef("Actual_group")==null,"receiver lookup must remain unbound");
    var invalid=SyntaxTree.FromText("class R; rand int x; endclass class C; int limit; "+
        "static function void run(R r); if (!r.randomize() with {x==local::limit;}) $stop; endfunction endclass module t; C c; endmodule");
    var noInstance=UhdmElaborator.ElaborateResult([invalid],new ElaborationOptions { TopModule="t" });
    AssertTrue(!noInstance.TryGetValue(out _,out var diagnostic) &&
        diagnostic!.Message.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT"),"static method has no caller instance");
    foreach (var field in new[] { "int missing;" })
    {
        var bad=SyntaxTree.FromText("class R; rand int x; endclass class C; "+field+
            " R r; function void run(); if (!r.randomize() with {x==local::limit;}) $stop; endfunction endclass module t; C c; endmodule");
        var rejected=UhdmElaborator.ElaborateResult([bad],new ElaborationOptions { TopModule="t" });
        AssertTrue(!rejected.TryGetValue(out _,out var why) && why!.Message.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT"),field);
    }
    foreach (var field in new[] { "static int limit;", "byte limit;" })
        AssertGeneral("class R; rand int x; endclass class C; "+field+
            " R r; function void run(); if (!r.randomize() with {x==local::limit;}) $stop; endfunction endclass module t; C c; endmodule",field);
});

RunTest("class_parameter_identity", () =>
{
    var tree=SyntaxTree.FromText("""
        class C #(int LIMIT=3);
          rand int x;
          constraint bound { x<=LIMIT; };
        endclass
        module t;
          C#() a;
          C#(5) b;
          C#(.LIMIT(5)) c;
          C#(3) d;
        endmodule
        """);
    var result=UhdmElaborator.ElaborateResult([tree],new ElaborationOptions { TopModule="t" });
    AssertTrue(result.TryGetValue(out var graph,out var error),error?.Message ?? "class specialization");
    var db=UhdmDatabase.Load(graph!.ToPackedBytes());
    var defs=db.GetFactory(UhdmObjectType.ClassDefn);
    AssertEq(defs.Count,2);
    var limits=defs.Select(c=>c.GetFieldList("Constraints").Single().GetFieldList("Constraint_items")
        .Single().GetFieldList("Operands")[1].GetFieldString("VpiValue")).ToArray();
    AssertTrue(limits[0].EndsWith(":3",StringComparison.Ordinal) &&
        limits[1].EndsWith(":5",StringComparison.Ordinal),"specialized constraints");
});

RunTest("class_invalid_bindings", () =>
{
    foreach (var (source,code) in new[] {
        ("typedef class B; class A extends B; endclass class B extends A; endclass","VFE_INHERITANCE_CYCLE"),
        ("class A; endclass class A; endclass","VFE_DUPLICATE_CLASS"),
        ("class A #(int K=1); rand int x; endclass module u; A#(.NOPE(2)) a; endmodule","VFE_UNSUPPORTED_CLASS_ARGUMENT"),
        ("class A; int q[$:4]; endclass","VFE_UNSUPPORTED_ARRAY_SHAPE")
    })
    {
        var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source+" module t; endmodule")],
            new ElaborationOptions { TopModule=source.Contains("module u") ? "u" : "t" });
        AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains(code),code);
    }
});

RunTest("class_sequence_graph", () =>
{
    var tree=SyntaxTree.FromText("""
        class C; rand int x; endclass
        class D;
          rand C a[], q[$];
          function new(int n);
            a=new[n];
            foreach(a[i]) a[i]=new();
          endfunction
        endclass
        module t; D d; endmodule
        """);
    var g=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var fields=g.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="D").GetFieldList("Variables");
    AssertEq(fields[0].GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiDynamicArray);
    AssertEq(fields[1].GetFieldInt("VpiArrayType"),(long)UhdmVpi.VpiQueueArray);
    AssertTrue(fields.All(f=>f.GetFieldList("Ranges").Count==0),"no synthetic fixed axis");
    // The condition and both extent reads must target a, never its sibling q.
    var sizes=g.GetFactory(UhdmObjectType.MethodFuncCall);
    AssertEq(sizes.Count(),3);
    AssertTrue(sizes.All(call=>call.Name=="size" &&
        call.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")==fields[0]),"foreach size binding");
    AssertEq(g.GetFactory(UhdmObjectType.FuncCall).Single(f=>f.Name=="__new_array__").GetFieldList("Tf_call_args").Single().Name,"n");
});

RunTest("class_method_and_failure_tasks", () =>
{
    var tree=SyntaxTree.FromText("""
        class Packet;
          rand int x;
          int y;
          constraint bound { x > 0; }
          function void run();
            if (!randomize(y) with { y>3; y<5; }) $stop;
          endfunction
        endclass
        module t;
          Packet p;
          initial begin
            p=new;
            p.run();
            if (p.y!=4) $stop;
            $finish;
          end
        endmodule
        """);
    var g=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var cls=g.GetFactory(UhdmObjectType.ClassDefn).Single();
    var vars=cls.GetFieldList("Variables");
    AssertEq(vars.Count,2);
    AssertEq(vars[0].GetFieldInt("VpiRandType"),2L);
    AssertEq(vars[1].GetFieldInt("VpiRandType"),1L);
    AssertTrue(vars[0].GetFieldBool("VpiAutomatic"),"instance storage");
    AssertEq(cls.GetFieldList("Constraints").Single().Name,"bound");
    AssertEq(cls.GetFieldList("Task_funcs").Single().Name,"run");
    AssertEq(g.GetFactory(UhdmObjectType.ClassTypespec).Single().GetFieldRef("Class_defn"),cls);
    AssertEq(g.GetFactory(UhdmObjectType.MethodTaskCall).Single().Name,"run");
    AssertEq(g.GetFactory(UhdmObjectType.MethodFuncCall).Single().GetFieldRef("Prefix")!.Name,"this");
    var tasks=g.GetFactory(UhdmObjectType.SysTaskCall);
    AssertEq(tasks.Count(t=>t.Name=="$stop"),2);
    AssertEq(tasks.Count(t=>t.Name=="$finish"),1);
});

RunTest("class_unsupported_conjunct", () =>
{
    var tree=SyntaxTree.FromText("class C; rand int x; constraint c {x>1; soft x<w;} endclass module t; C c; endmodule");
    var bad=UhdmElaborator.ElaborateResult([tree],new ElaborationOptions { TopModule="t" });
    AssertTrue(!bad.TryGetValue(out _,out var error) &&
        error!.Message.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT"),"no partial class constraint");
    AssertGeneral("class C; rand int x; constraint c {x>1; soft x<7;} endclass module t; C c; endmodule");
});

RunTest("filtered_order", () =>
{
    var tree=SyntaxTree.FromText("class E; rand int x,y; int a; endclass module t; function automatic int draw(E e,int a); return e.randomize() with (x,y) { x>a; x<y; y<11; }; endfunction endmodule");
    var wrong=SyntaxTree.FromText("class E; rand int x,y; int a; endclass module t; function automatic int draw(E e,int a); return e.randomize() with (x,x) { x>a; x<y; y<11; }; endfunction endmodule");
    var bad=UhdmElaborator.ElaborateResult([wrong],new ElaborationOptions { TopModule="t" });
    AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT"),"reject duplicate filter");
    var g=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var block=g.GetFactory(UhdmObjectType.MethodFuncCall).Single().GetFieldRef("With")!;
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.field_order.2");
    var ops=block.GetFieldList("Constraint_items");
    AssertEq(ops.Count,3);
    var pair=ops[0].GetFieldList("Operands");
    AssertEq(pair[0].Name,"x");
    AssertTrue(pair[0].GetFieldRef("Actual_group")==null,"receiver field");
    AssertEq(pair[1].Name,"a");
    AssertTrue(pair[1].GetFieldRef("Actual_group")?.ObjectType==UhdmObjectType.IoDecl,"caller rhs");
    AssertEq(ops[1].GetFieldList("Operands")[0].Name,"x");
});

RunTest("field_order", () =>
{
    var tree=SyntaxTree.FromText("class E; rand int x,y,z; endclass module t; E e; int y,ok; initial ok=e.randomize() with { x<y; y>z; }; endmodule");
    var wrong=SyntaxTree.FromText("class E; rand int x,y,z; endclass module t; E e; int y,ok; initial ok=e.randomize() with { x<y; y>8'dx; }; endmodule");
    var bad=UhdmElaborator.ElaborateResult([wrong],new ElaborationOptions { TopModule="t" });
    AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT"),"reject unknown bound");
    var g=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var block=g.GetFactory(UhdmObjectType.MethodFuncCall).Single().GetFieldRef("With")!;
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.field_order.1");
    var ops=block.GetFieldList("Constraint_items");
    AssertEq(ops.Count,2);
    var pair=ops[0].GetFieldList("Operands");
    AssertEq(pair[0].Name,"x");
    AssertTrue(pair[0].GetFieldRef("Actual_group")==null,"receiver field");
    AssertEq(pair[1].Name,"y");
    AssertTrue(pair[1].GetFieldRef("Actual_group")==null,"receiver rhs");
    AssertEq(ops[1].GetFieldList("Operands")[0].Name,"y");
});

RunTest("receiver_bounds", () =>
{
    var tree=SyntaxTree.FromText("class E; rand bit [7:0] x,y; endclass module t; E e; int ok; initial ok=e.randomize() with { this.x>8'd3; y<8'd22; }; endmodule");
    var wrong=SyntaxTree.FromText("class E; rand bit [7:0] x,y; endclass module t; E e; int ok; initial ok=e.randomize() with { this.x>8'dx; y<8'd22; }; endmodule");
    var bad=UhdmElaborator.ElaborateResult([wrong],new ElaborationOptions { TopModule="t" });
    AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT"),"reject unknown bound");
    var g=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var block=g.GetFactory(UhdmObjectType.MethodFuncCall).Single().GetFieldRef("With")!;
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.hard_intervals.4");
    var ops=block.GetFieldList("Constraint_items");
    AssertEq(ops.Count,2);
    var pair=ops[0].GetFieldList("Operands");
    AssertEq(pair[0].Name,"x");
    AssertTrue(pair[0].GetFieldRef("Actual_group")==null,"receiver field");
    AssertEq(pair[1].GetFieldString("VpiValue"),"UINT:3");
    AssertEq(pair[1].GetFieldInt("VpiSize"),8L);
    AssertEq(ops[1].GetFieldList("Operands")[0].Name,"y");
});

RunTest("handle_slot", () =>
{
    var tree=SyntaxTree.FromText("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b[2]; int i,j,ok; initial ok=b[i].randomize() with { b[i].items[1].x>8'd3; items[1].x<22; }; endmodule");
    var wrong=SyntaxTree.FromText("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b[2]; int i,j,ok; initial ok=b[i].randomize() with { d[j].items[1].x>8'd3; items[1].x<22; }; endmodule");
    var bad=UhdmElaborator.ElaborateResult([wrong],new ElaborationOptions { TopModule="t" });
    AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT"),"reject undeclared index root");
    AssertGeneral("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b[2]; int i,j,ok; initial ok=b[i].randomize() with { b[j].items[1].x>8'd3; items[1].x<22; }; endmodule");
    var g=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var block=g.GetFactory(UhdmObjectType.MethodFuncCall).Single().GetFieldRef("With")!;
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.handle_slot.1");
    var ops=block.GetFieldList("Constraint_items");
    AssertEq(ops.Count,2);
    var lhs=ops[0].GetFieldList("Operands")[0].GetFieldList("Path_elems");
    AssertEq(lhs.Count,2);
    AssertEq(lhs[0].Name,"items");
    AssertEq(lhs[0].GetFieldRef("VpiIndex")!.GetFieldString("VpiValue"),"INT:1");
    AssertEq(lhs[1].Name,"x");
    AssertEq(ops[0].GetFieldList("Operands")[1].GetFieldInt("VpiSize"),8L);
});

RunTest("handle_foreach", () =>
{
    var tree=SyntaxTree.FromText("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b; int ok; initial ok=b.randomize() with { foreach (items[i]) { items[i].x>3; items[i].x<22; } }; endmodule");
    var wrong=SyntaxTree.FromText("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b; int ok; initial ok=b.randomize() with { foreach (items[i]) { items[i].x>3; items[j].x<22; } }; endmodule");
    var bad=UhdmElaborator.ElaborateResult([wrong],new ElaborationOptions { TopModule="t" });
    AssertTrue(!bad.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT"),"reject foreign iterator");
    var g=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var block=g.GetFactory(UhdmObjectType.MethodFuncCall).Single().GetFieldRef("With")!;
    AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.handle_foreach.1");
    var loop=block.GetFieldList("Constraint_items").Single();
    AssertEq(loop.ObjectType,UhdmObjectType.ConstrForeach);
    AssertEq(loop.GetFieldRef("Variable")!.Name,"items");
    AssertEq(loop.GetFieldList("VpiLoopVars").Single().Name,"i");
    var ops=loop.GetFieldList("Constraint_exprs");
    AssertEq(ops.Count,2);
    AssertEq(ops[0].GetFieldList("Operands")[0].Name,"x");
    AssertEq(ops[1].GetFieldList("Operands")[1].GetFieldString("VpiValue"),"INT:22");
});

RunTest("object_path_inputs", () =>
{
    var tree=SyntaxTree.FromText("class B; rand int x,sel; int wanted; endclass class A; B b; endclass module t; A a; int wanted,ok; initial begin ok=a.b.randomize() with { a.b.x<3; }; ok=a.b.randomize() with { x==local::wanted; }; ok=a.b.randomize() with { x==wanted; }; ok=a.b.randomize() with { if (a.b.sel==1) a.b.x==local::wanted; }; ok=a.b.randomize() with { if (sel==2) x==wanted; }; ok=a.b.randomize() with { if (wanted==97) x==11; }; end endmodule");
    var other=SyntaxTree.FromText("class B; rand int x; endclass class A; B b; endclass module t; A a,other; int ok; initial ok=a.b.randomize() with { other.b.w<3; }; endmodule");
    var result=UhdmElaborator.ElaborateResult([other],new ElaborationOptions { TopModule="t" });
    AssertTrue(!result.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT"),
               "undeclared member");
    AssertGeneral("class B; rand int x; endclass class A; B b; endclass module t; A a,other; int ok; initial ok=a.b.randomize() with { x<other.b.x; }; endmodule");
    var db=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var calls=db.GetFactory(UhdmObjectType.MethodFuncCall).ToArray();
    AssertEq(calls.Length,6);
    for (int i=3;i<6;i++)
    {
        var block=calls[i].GetFieldRef("With")!;
        AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.hard_intervals.8");
        var items=block.GetFieldList("Constraint_items");
        AssertEq(items.Count,2);
        var guard=items[0].GetFieldList("Operands");
        var rhs=items[1].GetFieldList("Operands")[1];
        if (i==3)
        {
            var path=guard[0].GetFieldList("Path_elems");
            var root=calls[i].GetFieldRef("Prefix")!.GetFieldList("Path_elems")[0];
            AssertEq(path.Count,3);
            AssertEq(path[2].Name,"sel");
            var decl=path[0].GetFieldRef("Actual_group");
            AssertTrue(decl!=null && decl==root.GetFieldRef("Actual_group"),"guard root");
        }
        else AssertEq(guard[0].Name,i==4 ? "sel" : "wanted");
        AssertEq(rhs.GetFieldRef("Actual_group")!=null,i==3);
    }
    for (int i=0;i<3;i++)
    {
        var block=calls[i].GetFieldRef("With")!;
        AssertEq(block.GetFieldList("Attributes").Single().Name,"vfe.hard_intervals.7");
        var operands=block.GetFieldList("Constraint_items").Single().GetFieldList("Operands");
        var prefix=calls[i].GetFieldRef("Prefix")!.GetFieldList("Path_elems");
        AssertEq(prefix.Count,2);
        AssertEq(prefix[1].Name,"b");
        if (i==0)
        {
            var path=operands[0].GetFieldList("Path_elems");
            AssertEq(path.Count,3);
            AssertEq(path[2].Name,"x");
            var decl=prefix[0].GetFieldRef("Actual_group");
            AssertTrue(decl!=null && path[0].GetFieldRef("Actual_group")==decl,"bound root");
        }
        else
        {
            AssertEq(operands[1].Name,"wanted");
            AssertEq(operands[1].GetFieldRef("Actual_group")!=null,i==1);
        }
    }
});

RunTest("guarded_scope_draws", () =>
{
    var tree=SyntaxTree.FromText("class C; static int n; endclass class B; C q[$]; endclass module t; B b; int i,a,ok; initial ok=std::randomize(a) with { if (b.q[i].n>1) { a inside {[0:(b.q[i].n-1)]}; a!=0; } }; endmodule");
    var db=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var call=db.GetFactory(UhdmObjectType.MethodFuncCall).Single();
    AssertEq(call.Name,"vfe.std.guarded.1");
    AssertEq(call.GetFieldRef("Prefix")!.Name,"a");
    AssertEq(call.GetFieldList("Tf_call_args").Single().GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiGtOp);
    var terms=call.GetFieldRef("With")!.GetFieldList("Constraint_items");
    AssertEq(terms.Count,2);
    AssertEq(terms[0].GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiLogAndOp);
    AssertEq(terms[1].GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiNeqOp);
    var member=call.GetFieldList("Tf_call_args").Single().GetFieldList("Operands")[0];
    var path=member.GetFieldList("Path_elems");
    AssertEq(path.Count,2);
    AssertEq(path[1].Name,"n");
    AssertTrue(path[0].ObjectType==UhdmObjectType.BitSelect,"indexed receiver");
    var idx=path[0].GetFieldRef("VpiIndex")!;
    AssertEq(idx.Name,"i");
    AssertTrue(idx.GetFieldRef("Actual_group")!=null,"bound iterator");
    AssertEq(path[0].GetFieldRef("Actual_group")!.GetFieldList("Path_elems")[1].Name,"q");
});

RunTest("fixed_and_tuple_scope_draws", () =>
{
    const string src="""
        module t; bit [94:0] words[4]; int i,ok;
          initial begin
            ok=std::randomize(words) with { foreach (words[k]) { words[k] < 95'd4294967297; }};
            foreach (words[i]) ok=std::randomize(words[i]) with { words[i] >= 95'd3; words[i] < 95'd6; };
            foreach (words[i]) ok=std::randomize(words[i]) with { words[i] < 95'd10; };
            ok=std::randomize(i);
          end
        endmodule
        """;
    var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions {TopModule="t"});
    AssertTrue(result.TryGetValue(out var db,out var why),why?.Message ?? "fixed draw");
    var g=UhdmDatabase.Load(db!.ToPackedBytes());
    var body=g.GetFactory(UhdmObjectType.ConstrForeach).Single();
    var item=body.GetFieldList("Constraint_exprs").Single().GetFieldList("Operands");
    AssertEq(item[1].GetFieldInt("VpiSize"),95);
    AssertEq(item[1].GetFieldString("VpiValue"),"DEC:4294967297");
    AssertTrue(item[0].GetFieldRef("VpiIndex")!.GetFieldRef("Actual_group")==
        body.GetFieldList("VpiLoopVars").Single(),"lost foreach iterator");
    var calls=g.GetFactory(UhdmObjectType.MethodFuncCall);
    var slots=calls.Where(c=>c.Name=="vfe.std.fixed.1").Select(c=>c.GetFieldRef("Prefix")!)
        .Where(p=>p.ObjectType==UhdmObjectType.BitSelect).ToArray();
    AssertEq(slots.Length,2);
    var indices=slots.Select(n=>n.GetFieldRef("VpiIndex")!.GetFieldRef("Actual_group")!.Name).ToArray();
    AssertTrue(indices[0]!=indices[1] && !indices.Contains("i"),"iterator storage escaped loop");
    AssertEq(calls.Single(c=>c.Name=="vfe.std.free.1").GetFieldRef("Prefix")!.Name,"i");
    foreach (var edit in new[]{"words[i]","words[k+1]","soft words[k]","words[0]"})
    {
        var tree=SyntaxTree.FromText(src.Replace("words[k] <",edit+" <"));
        var made=UhdmDatabase.Load(UhdmElaborator.Elaborate([tree],new ElaborationOptions {TopModule="t"}).Database.ToPackedBytes());
        AssertEq(made.GetFactory(UhdmObjectType.MethodFuncCall).Count(c=>c.Name=="vfe.std.general.1"),1);
    }
    foreach (var edit in new[]{"words[j]"})
    {
        var bad=src.Replace("words[k] <",edit+" <");
        var error=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad)],new ElaborationOptions {TopModule="t"});
        AssertTrue(!error.TryGetValue(out _,out var reason) &&
            reason!.Message.Contains("VFE_UNSUPPORTED_SCOPE_RANDOMIZE"),edit);
    }
});

RunTest("joint_scope_draws", () =>
{
    var tree = SyntaxTree.FromText("class C; int n; endclass module t; int a, ok, lim; C c; initial ok=std::randomize(a,c.n) with { 2<a; a<lim; c.n==a+1; }; endmodule");
    var db = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var call = db.GetFactory(UhdmObjectType.MethodFuncCall).Single();
    AssertEq(call.Name,"vfe.std.joint.1");
    AssertEq(call.GetFieldRef("Prefix")!.Name,"a");
    AssertEq(call.GetFieldList("Tf_call_args").Single().GetFieldList("Path_elems")[1].Name,"n");
    var terms = call.GetFieldRef("With")!.GetFieldList("Constraint_items");
    AssertEq(terms.Count,3);
    AssertEq(terms[2].GetFieldList("Operands")[1].GetFieldInt("VpiOpType"),(long)UhdmVpi.VpiAddOp);
    foreach (var clause in new[] {"std::randomize(a,b) with {a>1; z==2;}","std::randomize(a,b) with {soft b>a;}"})
    {
        var t = SyntaxTree.FromText("module t; int a,b,z; initial z="+clause+"; endmodule");
        var made = UhdmDatabase.Load(UhdmElaborator.Elaborate([t]).Database.ToPackedBytes());
        AssertEq(made.GetFactory(UhdmObjectType.MethodFuncCall).Single().Name,"vfe.std.general.1");
    }
    foreach (var clause in new[] {"std::randomize(a,a) with {a>2;}"})
    {
        var t = SyntaxTree.FromText("module t; int a,b,z; initial z="+clause+"; endmodule");
        var result = UhdmElaborator.ElaborateResult([t],new ElaborationOptions { TopModule="t" });
        AssertTrue(!result.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_SCOPE_RANDOMIZE"),clause);
    }
});

RunTest("selected_dimensions", () =>
{
    var tree = SyntaxTree.FromText("module t; int cells[4:3][1:3]; int ok; initial ok=std::randomize(cells[4][2]) with {cells[4][2] inside {[7:9]};}; endmodule");
    var graph = UhdmDatabase.Load(UhdmElaborator.Elaborate([tree]).Database.ToPackedBytes());
    var call = graph.GetFactory(UhdmObjectType.MethodFuncCall).Single();
    var axes = call.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")!.GetFieldList("Attributes");
    AssertEq(axes.Count,2);
    AssertEq(axes[0].Name,"vfe.fixed_axis.1");
    AssertEq(axes[0].GetFieldString("VpiValue"),"4:3");
    AssertEq(axes[1].GetFieldString("VpiValue"),"1:3");
    AssertEq(call.GetFieldList("Tf_call_args").Count,2);
    var invalid = SyntaxTree.FromText("module t; const int a[2]='{1,2}; int ok; initial ok=std::randomize(a[1]) with {a[1] inside {[1:2]};}; endmodule");
    var result = UhdmElaborator.ElaborateResult([invalid], new ElaborationOptions { TopModule = "t" });
    AssertTrue(!result.TryGetValue(out _,out var error) && error!.Message.Contains("VFE_UNSUPPORTED_SCOPE_RANDOMIZE"),"constant storage");
    var observer = SyntaxTree.FromText("class Leaf; int d[2]; endclass class Root; Leaf child; endclass module t; Root r; int ok; initial ok=r.randomize(child) with {child.d[1] inside {[2:6]};}; endmodule");
    var check = UhdmDatabase.Load(UhdmElaborator.Elaborate([observer]).Database.ToPackedBytes());
    var guard = check.GetFactory(UhdmObjectType.MethodFuncCall).Single();
    AssertEq(guard.Name,"vfe.object.selection.1");
    AssertEq(string.Join(".",guard.GetFieldRef("Prefix")!.GetFieldList("Path_elems").Select(p => p.Name)),"r.child.d");
    AssertEq(guard.GetFieldList("Tf_call_args").Count,1);
});

RunTest("selected_scope_draws", () =>
{
    var tree = SyntaxTree.FromText("class Box; int q[$]; int d[]; endclass module t; Box b; int a[4]; int x,i,ok; initial begin ok=std::randomize(a[i]) with {a[i] inside {[2:6]};}; ok=std::randomize(b.d[1]) with {b.d[1] inside {[4:8]};}; ok=std::randomize(x) with {x inside {b.q};}; end endmodule");
    var result = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "t" });
    AssertTrue(result.TryGetValue(out var db, out var error), $"selections {error?.Message}");
    var graph = UhdmDatabase.Load(db!.ToPackedBytes());
    var calls = graph.GetFactory(UhdmObjectType.MethodFuncCall);
    AssertEq(calls.Count, 3);
    foreach (var call in calls)
    {
        AssertEq(call.Name, "vfe.std.randomize.2");
        var path = call.GetFieldRef("Prefix")!;
        var root = path.ObjectType == UhdmObjectType.HierPath ? path.GetFieldList("Path_elems")[0] : path;
        AssertEq(root.GetFieldRef("Actual_group")!.Name, root.Name);
        var op = call.GetFieldRef("With")!.GetFieldList("Constraint_items").Single();
        AssertTrue(op.GetFieldList("Operands")[0] == path, "target identity");
        AssertEq(call.GetFieldList("Tf_call_args").Count, root.Name == "x" ? 0 : 1);
        var rhs = op.GetFieldList("Operands")[1];
        if (root.Name == "x") AssertEq(rhs.GetFieldList("Path_elems")[1].Name, "q");
        else AssertEq(rhs.GetFieldRef("Right_expr")!.GetFieldString("VpiValue"), root.Name == "a" ? "INT:6" : "INT:8");
    }
    foreach (var term in new[] { "a[2] inside {[2:6]}", "a[i] inside {[8:2]}", "a[i] inside {missing.q}", "soft a[i] inside {[2:6]}" })
    {
        var invalid = SyntaxTree.FromText("module t; int a[4]; int i,ok; initial ok=std::randomize(a[i]) with {" + term + ";}; endmodule");
        var failed = UhdmElaborator.ElaborateResult([invalid], new ElaborationOptions { TopModule = "t" });
        AssertTrue(!failed.TryGetValue(out _, out var reason) && reason!.Message.Contains("VFE_UNSUPPORTED_SCOPE_RANDOMIZE"), term);
    }
});

RunTest("packed_member_sign_survives_select_roundtrip", () =>
{
    var tree = SyntaxTree.FromText("""
        module top;
          typedef struct packed { logic [3:0] a; logic signed [3:0] b; } pair;
          pair items[2];
          initial $display("%d %d", items[1].a, items[1].b);
        endmodule
        """);
    var result = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "top" });
    AssertTrue(result.TryGetValue(out var db, out var error), $"member elaboration: {error?.Message}");
    var graph = UhdmDatabase.Load(db!.ToPackedBytes());
    var signs = graph.GetFactory(UhdmObjectType.PartSelect)
        .Where(ps => ps.GetFieldBool("VpiStructMember"))
        .Select(ps => ps.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldBool("VpiSigned"))
        .ToArray();
    AssertTrue(signs.Length == 2 && signs.Contains(true) && signs.Contains(false), "both member signs preserved");
});

RunTest("uhdm_integration_suite_parity_regressions", () =>
{
    var tree = SyntaxTree.FromText("""
        package parity_util_pkg;
            parameter logic [3:0] MUBI_TRUE = 4'b1010;
            function automatic int unsigned idx_width(input int unsigned n);
                if (n > 32'd1) begin
                    return unsigned'($clog2(n));
                end else begin
                    return 32'd1;
                end
            endfunction
        endpackage

        module parity_imp_sub (
            input  logic a,
            output logic g
        );
            assign g = a;
        endmodule

        module parity_int_top #(
            parameter int unsigned Width = 2,
            localparam int unsigned CntW = parity_util_pkg::idx_width(Width)
        ) (
            input  logic clk,
            input  logic a,
            input  logic b,
            output logic [CntW-1:0] cnt_o,
            output logic            imp_o,
            output logic            sel_out
        );
            wire forward_sel = a & grant_valid;
            assign sel_out = forward_sel;

            parity_imp_sub u_sub (.a(a), .g(grant_valid));

            task empty_statement;
            endtask

            always @(posedge clk) begin
                empty_statement;
            end

            assign cnt_o = '0;
            assign imp_o = (a -> b) && (a <-> b);
        endmodule
        """);

    var opts = new ElaborationOptions
    {
        TopModule = "parity_int_top",
        ParamOverrides = new Dictionary<string, long> { ["Width"] = 16 },
    };
    var res = UhdmElaborator.ElaborateResult([tree], opts);
    AssertTrue(res.TryGetValue(out var db, out var err), $"unexpected elab error: {err?.Message}");

    bool foundCnt = false;
    foreach (var port in db!.GetFactory(UhdmObjectType.Port))
    {
        if (port.GetFieldString("VpiName") == "cnt_o")
        {
            AssertEq(port.GetFieldInt("VpiSize"), 4L);
            foundCnt = true;
        }
    }
    AssertTrue(foundCnt, "expected cnt_o port");

    bool hasImply = false, hasIff = false;
    foreach (var op in db.GetFactory(UhdmObjectType.Operation))
    {
        if (op.GetFieldInt("VpiOpType") == UhdmVpi.VpiImplyOp) hasImply = true;
        if (op.GetFieldInt("VpiOpType") == UhdmVpi.VpiIffOp) hasIff = true;
    }
    AssertTrue(hasImply, "expected VpiImplyOp");
    AssertTrue(hasIff, "expected VpiIffOp");

    bool foundGvNet = false, foundGvBound = false;
    foreach (var m in db.GetFactory(UhdmObjectType.ModuleInst))
    {
        if (m.GetFieldString("VpiName") == "parity_int_top")
        {
            foreach (var n in m.GetFieldList("Nets"))
                if (n.GetFieldString("VpiName") == "grant_valid") foundGvNet = true;
            foreach (var ca in m.GetFieldList("Cont_assigns"))
            {
                if (ca.GetFieldRef("Lhs")?.GetFieldString("VpiName") == "forward_sel" &&
                    ca.GetFieldRef("Rhs") is { } rhs)
                {
                    foreach (var op in rhs.GetFieldList("Operands"))
                    {
                        if (op.ObjectType == UhdmObjectType.RefObj &&
                            op.GetFieldString("VpiName") == "grant_valid" &&
                            op.GetFieldRef("Actual_group") is not null)
                            foundGvBound = true;
                    }
                }
            }
        }
    }
    AssertTrue(foundGvNet, "expected implicit port net grant_valid in Nets");
    AssertTrue(foundGvBound, "expected grant_valid RefObj bound in forward_sel");

    foreach (var bg in db.GetFactory(UhdmObjectType.Begin))
        foreach (var st in bg.GetFieldList("Stmts"))
            AssertTrue(st.ObjectType != UhdmObjectType.RefObj, "task enable must not be RefObj stmt");

    bool hasPkgParam = false;
    foreach (var pkg in db.Designs[0].GetFieldList("AllPackages"))
        foreach (var prm in pkg.GetFieldList("Parameters"))
            if (prm.GetFieldString("VpiName") == "MUBI_TRUE" && prm.GetFieldInt("VpiSize") == 4)
                hasPkgParam = true;
    AssertTrue(hasPkgParam, "expected MUBI_TRUE Parameter (size 4) on Package node");
});

RunTest("constraint_braces_progress", () =>
{
    ParseOk("class C; rand bit a,b; constraint c { {a,b} != 0; if(a) { {b,a} == 2; } else {a,b} != 1; } endclass");
    var bad = SyntaxTree.FromText("class C; constraint c { , ) ; } endclass");
    AssertTrue(bad.Diagnostics.HasErrors, "expected constraint recovery diagnostic");
});

RunTest("driver_delay_slots", () =>
{
    var tree = SyntaxTree.FromText("module t; bit d; wire #3 n, m=d; assign #2 n=d; endmodule");
    var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), $"unexpected elab error: {err?.Message}");
    int nets = 0, drivers = 0;
    foreach (var net in db!.GetFactory(UhdmObjectType.LogicNet))
        foreach (var ctrl in net.GetFieldList("Exprs"))
            if (ctrl.GetFieldString("VpiDelay") == "#3") ++nets;
    foreach (var ca in db.GetFactory(UhdmObjectType.ContAssign))
        if (ca.GetFieldRef("Delay")?.GetFieldString("VpiDelay") == "#2") ++drivers;
    AssertTrue(nets == 2 && drivers == 1, $"controls {nets} {drivers}");
    var array = SyntaxTree.FromText("module t; wire [3:0] #5 n[2]; endmodule");
    var arrRes = UhdmElaborator.ElaborateResult([array], new ElaborationOptions { TopModule = "t" });
    AssertTrue(arrRes.TryGetValue(out var arrDb, out var arrErr), $"unexpected array delay error: {arrErr?.Message}");
    AssertTrue(arrDb!.GetFactory(UhdmObjectType.ArrayVar)
        .Any(a => a.Name == "n" && a.GetFieldList("Attributes").Any(attr => attr.Name == "vfe.net_delay.1" && attr.GetFieldString("VpiValue") == "#5")),
        "expected vfe.net_delay.1 attribute on array net");
    AssertTrue(arrDb.GetFactory(UhdmObjectType.ArrayVar)
        .Any(a => a.Name == "n" && a.GetFieldList("Variable_drivers").Any(c =>
            c.ObjectType == UhdmObjectType.DelayControl && c.GetFieldString("VpiDelay") == "#5" && c.GetFieldRef("Delay") is not null)),
        "expected the declaration delay as a control of the array net");
});

RunTest("wide_unsized_decimal", () =>
{
    var tree = SyntaxTree.FromText("""
        module t;
            localparam logic [128:0] P = 442093479423423857275364882039482723489;
            logic [128:0] x;
            initial x = 442093479423423857275364882039482723489;
        endmodule
        """);
    var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), $"unexpected elab error: {err?.Message}");
    const string digits = "4c981b65ec9f1518056baf835155aca1";
    var stored = db!.GetFactory(UhdmObjectType.Assignment).Single().GetFieldRef("Rhs")!;
    AssertTrue(stored.GetFieldInt("VpiSize") > 129 && stored.GetFieldString("VpiValue").EndsWith("1" + digits, StringComparison.OrdinalIgnoreCase),
        $"truncated literal {stored.GetFieldInt("VpiSize")} {stored.GetFieldString("VpiValue")}");
    AssertTrue(db.GetFactory(UhdmObjectType.Parameter).Any(p => p.Name == "P" &&
        p.GetFieldString("VpiValue").EndsWith("1" + digits, StringComparison.OrdinalIgnoreCase)), "truncated parameter");
});

RunTest("automatic_array_pattern", () =>
{
    var tree = SyntaxTree.FromText("""
        module t;
            task automatic k(int n);
                int a[3] = '{n, n, n};
                int b[3] = '{3{n}};
            endtask
            initial begin automatic int c[3] = '{0: 1, default: 2}; k(1); end
        endmodule
        """);
    var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), $"unexpected elab error: {err?.Message}");
    foreach (var name in new[] { "a", "b", "c" })
    {
        AssertTrue(db!.GetFactory(UhdmObjectType.ArrayVar).Any(v => v.Name == name && v.GetFieldBool("VpiAutomatic")), $"static storage {name}");
        AssertTrue(db.GetFactory(UhdmObjectType.Assignment).Any(s => s.GetFieldRef("Lhs")?.Name == name), $"lost initializer {name}");
    }
});

RunTest("uhdm_packed_union_localparam_regression", () =>
{
    var tree = SyntaxTree.FromText("""
        module union_lp_test (
            output logic [5:0] out_hi,
            output logic [5:0] out_lo,
            output logic [11:0] out_raw,
            output logic [3:0] out_ashr
        );
            typedef struct packed {
                logic [5:0] hi;
                logic [5:0] lo;
            } pair_s;
            typedef union packed {
                pair_s s;
                logic [11:0] raw;
            } u_t;
            function automatic u_t fn_build(input logic [5:0] x, input logic [5:0] y);
                u_t tmp;
                tmp = '0;
                tmp.s.hi = x ^ y;
                tmp.s.lo = x + y;
                return tmp;
            endfunction
            localparam u_t LP_CFG = fn_build(6'd19, 6'd44);
            assign out_hi = LP_CFG.s.hi;
            assign out_lo = LP_CFG.s.lo;
            assign out_raw = LP_CFG.raw;
            assign out_ashr = $unsigned($signed(4'd12) >>> 2);
        endmodule
        """);
    var opts = new ElaborationOptions { TopModule = "union_lp_test" };
    var res = UhdmElaborator.ElaborateResult([tree], opts);
    AssertTrue(res.TryGetValue(out var db, out var err), $"unexpected elab error: {err?.Message}");

    UhdmNode? top = null;
    foreach (var m in db!.GetFactory(UhdmObjectType.ModuleInst))
        if (m.GetFieldString("VpiName") == "union_lp_test") { top = m; break; }
    AssertTrue(top is not null, "expected union_lp_test ModuleInst");

    bool foundLp = false;
    foreach (var p in top!.GetFieldList("Parameters"))
    {
        if (p.GetFieldString("VpiName") == "LP_CFG")
        {
            AssertEq(p.GetFieldInt("VpiSize"), 12L);
            foundLp = true;
        }
    }
    AssertTrue(foundLp, "expected LP_CFG Parameter");

    int matched = 0;
    foreach (var ca in top.GetFieldList("Cont_assigns"))
    {
        string? nm = ca.GetFieldRef("Lhs")?.GetFieldString("VpiName");
        var rhs = ca.GetFieldRef("Rhs");
        if (nm is null || rhs is null) continue;
        if (nm is "out_hi" or "out_lo")
        {
            AssertEq(rhs.GetFieldInt("VpiSize"), 6L);
            AssertEq(rhs.GetFieldString("VpiValue").ToLowerInvariant(), "hex:3f");
            matched++;
        }
        else if (nm == "out_raw")
        {
            AssertEq(rhs.GetFieldInt("VpiSize"), 12L);
            AssertEq(rhs.GetFieldString("VpiValue").ToLowerInvariant(), "hex:fff");
            matched++;
        }
        else if (nm == "out_ashr")
        {
            AssertEq(rhs.GetFieldInt("VpiSize"), 4L);
            AssertEq(rhs.GetFieldString("VpiValue").ToLowerInvariant(), "hex:f");
            matched++;
        }
    }
    AssertEq(matched, 4);
});

RunTest("uhdm_sv_tests_and_interface_array_regressions", () =>
{
    var tMisc = ParseOk("""
        `define PASTE_M(ARG) \
            if (1) begin: size``ARG \
                assign var_``ARG = 1'b1; \
            end
        `define DEF_M(x, y) \
            `ifndef x \
                `define x (y) \
            `endif
        `DEF_M(BAZ_VAL,
            1 ?
                42 :
                7)

        package chk_pkg;
            checker my_chk(a);
            endchecker
        endpackage

        module req_mod #(parameter int REQ_P);
            logic x;
        endmodule

        module baz_mod(input q);
        endmodule

        module n_mod #(parameter int f);
            logic thing;
        endmodule

        module misc_top;
            import chk_pkg::*;
            my_chk c1(1);

            localparam int j = 42;
            n_mod #(j + 5) n1();
            bind n_mod baz_mod bz(.q(b_imp));

            wire [3:0] aa = 4'd8, bb = 4'd5;
            assign imp_c = |(aa | bb);

            reg toggle = 0;
            wire clk = 0;
            always @(edge clk) toggle = ~toggle;

            logic var_4K;
            `PASTE_M(4K)
            localparam int baz_lp = `BAZ_VAL;
        endmodule
        """);
    var rMisc = UhdmElaborator.ElaborateResult([tMisc], new ElaborationOptions());
    AssertTrue(rMisc.TryGetValue(out var dbMisc, out var errMisc), $"misc error: {errMisc?.Message}");

    var tops = new List<string>();
    UhdmNode? mtop = null;
    foreach (var m in dbMisc!.GetFactory(UhdmObjectType.ModuleInst))
    {
        if (m.GetFieldBool("VpiTopModule")) tops.Add(m.GetFieldString("VpiName"));
        if (m.GetFieldString("VpiName") == "misc_top") mtop = m;
    }
    AssertEq(tops.Count, 1);
    AssertEq(tops[0], "misc_top");
    AssertTrue(mtop!.GetFieldList("Nets").Any(n => n.GetFieldString("VpiName") == "imp_c"), "expected imp_c");
    var bazLp = mtop.GetFieldList("Parameters").First(p => p.GetFieldString("VpiName") == "baz_lp");
    AssertEq(bazLp.GetFieldRef("Expr")!.GetFieldString("VpiValue"), "INT:42");

    bool hasDualEdge = dbMisc.GetFactory(UhdmObjectType.Operation)
        .Any(op => op.GetFieldInt("VpiOpType") == UhdmVpi.VpiEventOrOp && op.GetFieldList("Operands").Count == 2);
    AssertTrue(hasDualEdge, "expected always @(edge clk) EventOrOp");

    var tIf = ParseOk("""
        interface intf_t #(parameter int P = 0);
            int val;
            modport mod(input val);
        endinterface

        module sub_wrap(input logic d);
            intf_t #(3) i1();
        endmodule

        module dut_hier(intf_t pi);
            localparam int LP_P = pi.P;
        endmodule

        module dut_na(x, y);
            intf_t x;
            localparam int LP_X = x.P;
            wire int w_y = y.val;
            intf_t.mod y;
        endmodule

        module sub_arr(intf_t iface [3:2]);
            assign iface[2].val = iface[3].val;
        endmodule

        interface mp_bus_if;
            logic clk;
            logic [7:0] data;
            modport data_only(output data);
        endinterface

        module mp_child(mp_bus_if bus);
            assign bus.data = 8'h55;
        endmodule

        module mp_parent(mp_bus_if.data_only bus);
            mp_child u_c(.bus(bus));
        endmodule

        module iface_top;
            dut_hier dh(sw.i1);
            sub_wrap sw(.d(1'b0));
            intf_t #(7) i_na();
            dut_na dna(i_na, i_na);
            intf_t arr_i[1:0]();
            sub_arr sa(arr_i);
            mp_bus_if mp_bus();
            mp_parent u_mp(.bus(mp_bus.data_only));
        endmodule
        """);
    var rIf = UhdmElaborator.ElaborateResult([tIf], new ElaborationOptions { TopModule = "iface_top" });
    AssertTrue(rIf.TryGetValue(out var dbIf, out var errIf), $"iface error: {errIf?.Message}");

    UhdmNode? dh = null, dna = null, sa = null, u_c = null;
    foreach (var m in dbIf!.GetFactory(UhdmObjectType.ModuleInst))
    {
        switch (m.GetFieldString("VpiName"))
        {
            case "dh": dh = m; break;
            case "dna": dna = m; break;
            case "sa": sa = m; break;
            case "u_c": u_c = m; break;
        }
    }
    AssertTrue(dh is not null && dna is not null && sa is not null && u_c is not null, "expected dh, dna, sa, u_c");
    AssertEq(dh!.GetFieldList("Parameters").First(p => p.GetFieldString("VpiName") == "LP_P").GetFieldRef("Expr")!.GetFieldString("VpiValue"), "INT:3");
    AssertEq(dna!.GetFieldList("Parameters").First(p => p.GetFieldString("VpiName") == "LP_X").GetFieldRef("Expr")!.GetFieldString("VpiValue"), "INT:7");
    var p3High = sa!.GetFieldList("Ports").First(p => p.GetFieldString("VpiName") == "iface[3].val").GetFieldRef("High_conn")!.GetFieldString("VpiFullName");
    AssertEq(p3High, "arr_i[1].val");
    var ucDataHigh = u_c!.GetFieldList("Ports").First(p => p.GetFieldString("VpiName") == "bus.data").GetFieldRef("High_conn")!.GetFieldString("VpiFullName");
    var ucClkHigh = u_c!.GetFieldList("Ports").First(p => p.GetFieldString("VpiName") == "bus.clk").GetFieldRef("High_conn");
    AssertEq(ucDataHigh, "bus.data");
    AssertTrue(ucClkHigh is null, "u_c bus.clk should not have High_conn");

    var tFz = ParseOk("""
        typedef struct packed { logic [3:0] hi; logic [3:0] lo; } fz_pair_t;
        interface fz_if;
            logic [3:0] fwd;
            logic [3:0] rev;
        endinterface
        module fz_if_sub(fz_if bus [1:0]);
            assign bus[0].rev = bus[0].fwd;
            assign bus[1].rev = ~bus[1].fwd;
        endmodule
        module fz_leaf #(parameter int LW = 4, parameter int BIAS = 1) (
            input logic [LW-1:0] d_in,
            output logic [LW-1:0] d_out
        );
            logic [LW-1:0] acc;
            always_comb begin
                acc = d_in;
                for (int i = 0; i < 2; i++) begin
                    acc = acc ^ LW'(i + BIAS);
                end
                d_out = acc;
            end
        endmodule
        module fz_top(input logic [7:0] a, output logic [7:0] y, output logic [3:0] sy, output logic [3:0] iy);
            fz_pair_t ps_w;
            assign ps_w = a;
            assign sy = {<<{ps_w.hi}};
            for (genvar i = 0; i < 2; i++) begin : g
                fz_leaf #(.LW(4), .BIAS(i + 1)) u_leaf (.d_in(a[i*4 +: 4]), .d_out(y[i*4 +: 4]));
            end
            fz_if arr [1:0] ();
            assign arr[0].fwd = a[3:0];
            assign arr[1].fwd = a[7:4];
            fz_if_sub u_sub(.bus(arr));
            assign iy = arr[0].rev ^ arr[1].rev;
        endmodule
        """);
    var rFz = UhdmElaborator.ElaborateResult([tFz], new ElaborationOptions { TopModule = "fz_top" });
    AssertTrue(rFz.TryGetValue(out var dbFz, out var errFz), $"fz error: {errFz?.Message}");
    var fzTop = dbFz!.GetFactory(UhdmObjectType.ModuleInst).First(m => m.GetFieldString("VpiName") == "fz_top");
    AssertTrue(!fzTop.GetFieldList("Nets").Any(n => n.GetFieldString("VpiName") == "arr"), "must not create implicit net 'arr'");
    var syRhs = fzTop.GetFieldList("Cont_assigns")
        .First(ca => ca.GetFieldRef("Lhs")?.GetFieldString("VpiName") == "sy")
        .GetFieldRef("Rhs");
    AssertTrue(syRhs is not null && syRhs.ObjectType == UhdmObjectType.Operation &&
        syRhs.GetFieldInt("VpiOpType") == UhdmVpi.VpiStreamRLOp && syRhs.GetFieldInt("VpiSize") == 1 &&
        syRhs.GetFieldList("Operands").Count == 1,
        "streaming {<<{ps_w.hi}} should be a one-bit reverse stream of one operand");
    bool hasLoopVarRef = dbFz.GetFactory(UhdmObjectType.RefObj)
        .Any(ro => ro.GetFieldString("VpiName") == "i" && ro.GetFieldRef("Actual_group")?.ObjectType == UhdmObjectType.IntVar);
    AssertTrue(hasLoopVarRef, "expected child for-loop var 'i' not folded to outer genvar");
});

RunTest("uhdm_build_cache_hit_invalidation_and_parallel_hashing", () =>
{
    string dir = Path.Combine(Path.GetTempPath(), "vfe_cache_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        string top = Path.Combine(dir, "top.sv"), defs = Path.Combine(dir, "defs.svh"), outPath = Path.Combine(dir, "out.uhdm");
        const string topText = "`include \"defs.svh\"\nmodule ct(input logic [W-1:0] a, output logic [W-1:0] y);\n  assign y = a; // v1\nendmodule\n";
        File.WriteAllText(top, topText);
        File.WriteAllText(defs, "localparam W = 8;\n");

        UhdmCacheKey Key(string topName = "ct", string[]? defines = null, Dictionary<string, long>? prm = null) =>
            new(topName, LanguageVersion.V1800_2017, false, [top], [dir], defines ?? [], [], prm ?? new Dictionary<string, long>());

        AssertTrue(!UhdmBuildCache.TryCheckHit(outPath, Key()), "cold must miss");

        var sm = new SourceManager();
        sm.AddUserDirectory(dir);
        var tree = SyntaxTree.FromBuffer(sm.ReadSource(top), sm, ParseOptions.WithLanguageVersion(LanguageVersion.V1800_2017));
        var hashTask = UhdmBuildCache.BeginHashDependencies(sm.LoadedFilePaths);
        var db = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "ct" });
        AssertTrue(db.TryGetValue(out var udb, out var eerr), $"elab failed: {eerr?.Message}");
        AssertTrue(udb!.TrySave(outPath).IsOk, "save failed");
        UhdmBuildCache.SaveManifest(outPath, Key(), hashTask);
        AssertTrue(hashTask.Result.Length == 2, $"expected top.sv + defs.svh deps, got {hashTask.Result.Length}");

        AssertTrue(UhdmBuildCache.TryCheckHit(outPath, Key()), "warm must hit");

        // Same-size edit with preserved mtime must still miss (content hash, not metadata).
        var topTime = File.GetLastWriteTimeUtc(top);
        File.WriteAllText(top, topText.Replace("v1", "v2"));
        File.SetLastWriteTimeUtc(top, topTime);
        AssertTrue(!UhdmBuildCache.TryCheckHit(outPath, Key()), "same-size same-mtime edit must miss");
        File.WriteAllText(top, topText);
        File.SetLastWriteTimeUtc(top, topTime);
        AssertTrue(UhdmBuildCache.TryCheckHit(outPath, Key()), "restored top must hit");

        // Transitive include edit invalidates.
        File.WriteAllText(defs, "localparam W = 9;\n");
        AssertTrue(!UhdmBuildCache.TryCheckHit(outPath, Key()), "include edit must miss");
        File.WriteAllText(defs, "localparam W = 8;\n");
        AssertTrue(UhdmBuildCache.TryCheckHit(outPath, Key()), "restored include must hit");

        // Option changes invalidate.
        AssertTrue(!UhdmBuildCache.TryCheckHit(outPath, Key("other")), "top change must miss");
        AssertTrue(!UhdmBuildCache.TryCheckHit(outPath, Key(defines: ["FOO=1"])), "define change must miss");
        AssertTrue(!UhdmBuildCache.TryCheckHit(outPath, Key(prm: new Dictionary<string, long> { ["W"] = 4 })), "param change must miss");

        // Corrupt or delete the output.
        byte[] bytes = File.ReadAllBytes(outPath);
        byte[] bad = (byte[])bytes.Clone();
        bad[bad.Length / 2] ^= 0xFF;
        File.WriteAllBytes(outPath, bad);
        AssertTrue(!UhdmBuildCache.TryCheckHit(outPath, Key()), "corrupt output must miss");
        File.WriteAllBytes(outPath, bytes);
        AssertTrue(UhdmBuildCache.TryCheckHit(outPath, Key()), "restored output must hit");
        File.Delete(outPath);
        AssertTrue(!UhdmBuildCache.TryCheckHit(outPath, Key()), "deleted output must miss");
    }
    finally
    {
        try { Directory.Delete(dir, true); } catch (Exception) { }
    }
});

RunTest("uhdm_sva_throughout_intersect_within_first_match_and_accept_reject", () =>
{
    var tree = SyntaxTree.FromText("""
        module sva_ops_dut(
            input logic clk, rst, err, req, busy, ack, a, b, c, d
        );
            ap_throughout: assert property (@(posedge clk) req |-> (busy throughout (##2 ack)));
            ap_intersect:  assert property (@(posedge clk) (a ##1 b) intersect (c ##1 d));
            ap_within:     assert property (@(posedge clk) (a ##1 b) within (c ##[1:3] d));
            ap_firstmatch: assert property (@(posedge clk) first_match(a ##[1:2] b) |-> c);
            ap_accept:     assert property (@(posedge clk) accept_on(rst) (req |=> ack));
            ap_reject:     assert property (@(posedge clk) reject_on(err) (req |=> ack));
            ap_saccept:    assert property (@(posedge clk) sync_accept_on(rst) (req |=> ack));
            ap_sreject:    assert property (@(posedge clk) sync_reject_on(err) (req |=> ack));
        endmodule
        """);
    AssertTrue(tree.Diagnostics.Count == 0, "expected no parse diagnostics");
    var r = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "sva_ops_dut" });
    AssertTrue(r.TryGetValue(out var db, out var err), $"elab failed: {err?.Message}");

    int[] expectedOps = [
        UhdmVpi.VpiThroughoutOp,
        UhdmVpi.VpiWithinOp,
        UhdmVpi.VpiIntersectOp,
        UhdmVpi.VpiFirstMatchOp,
        UhdmVpi.VpiAcceptOnOp,
        UhdmVpi.VpiRejectOnOp,
        UhdmVpi.VpiSyncAcceptOnOp,
        UhdmVpi.VpiSyncRejectOnOp,
    ];
    void CheckDb(UhdmDatabase udb, string phase)
    {
        var ops = udb.GetFactory(UhdmObjectType.Operation);
        foreach (int code in expectedOps)
        {
            bool found = ops.Any(n => n.GetFieldInt("VpiOpType") == code);
            AssertTrue(found, $"missing SVA VpiOpType={code} in {phase}");
        }
    }
    CheckDb(db!, "elaborated");
    byte[] bytes = db!.ToPackedBytes();
    var rt = UhdmDatabase.Load(bytes.AsSpan());
    CheckDb(rt, "capnp roundtrip");
});

RunTest("force_release_and_mintypmax_lowering", () =>
{
    const string src = """
        module sub(input logic a, output logic y);
          logic subvar;
          assign y = a;
        endmodule

        module t;
          parameter int MTM = (1:2:3);
          localparam logic [7:0] W = (8'h11:8'h2a:8'hff);
          localparam string S = ("lo":"mid":"hi");
          logic a, b, d;
          logic [3:0] busa, busb, slc;
          logic [((1:4:8)-1):0] mtm_vec;
          logic [7:0] rt;
          string txt;
          sub u0(.a(a), .y(b));
          initial begin
            force d = a;
            force {busa, busb} = 8'h5a;
            force slc[2:1] = 2'b10;
            force u0.subvar = 1'b1;
            release d;
            release {busa, busb};
            release slc[2:1];
            release u0.subvar;
            rt = (8'd1 : W + 8'd1 : 8'd99);
            txt = S;
            mtm_vec = 4'd3;
          end
        endmodule
        """;
    var tree = SyntaxTree.FromText(src);
    AssertTrue(tree.Diagnostics.Count == 0, "expected clean parse");
    var r = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "t" });
    AssertTrue(r.TryGetValue(out var db, out var err), $"elab failed: {err?.Message}");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());

    var forces = rt.GetFactory(UhdmObjectType.Force).ToArray();
    var releases = rt.GetFactory(UhdmObjectType.Release).ToArray();
    AssertTrue(forces.Length == 4, $"expected 4 force nodes, got {forces.Length}");
    AssertTrue(releases.Length == 4, $"expected 4 release nodes, got {releases.Length}");
    AssertTrue(forces.All(f => f.GetFieldRef("Lhs") is not null && f.GetFieldRef("Rhs") is not null), "force Lhs/Rhs");
    AssertTrue(forces[1].GetFieldRef("Lhs")?.ObjectType == UhdmObjectType.Operation, "concat force Lhs");
    AssertTrue(forces[2].GetFieldRef("Lhs")?.ObjectType == UhdmObjectType.PartSelect, "slice force Lhs");
    AssertTrue(forces[3].GetFieldRef("Lhs")?.ObjectType == UhdmObjectType.HierPath, "hier force Lhs");
    AssertTrue(releases.All(rel => rel.GetFieldRef("Lhs") is not null), "release Lhs");

    var pMtm = rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "MTM");
    AssertTrue(pMtm.GetFieldString("VpiValue") == "INT:2", $"MTM expected INT:2, got {pMtm.GetFieldString("VpiValue")}");
    var pW = rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "W");
    AssertTrue(pW.GetFieldString("VpiValue") == "HEX:2a", $"W expected HEX:2a, got {pW.GetFieldString("VpiValue")}");
    var mtmVec = rt.GetFactory(UhdmObjectType.LogicVar).Single(v => v.Name == "mtm_vec");
    AssertTrue(mtmVec.GetFieldInt("VpiSize") == 4, $"mtm_vec expected width 4, got {mtmVec.GetFieldInt("VpiSize")}");
    var txtAsgn = rt.GetFactory(UhdmObjectType.Assignment).Single(a => a.GetFieldRef("Lhs")?.Name == "txt");
    AssertTrue(txtAsgn.GetFieldRef("Rhs")?.GetFieldString("VpiValue") == "STRING:mid",
        $"txt expected STRING:mid, got {txtAsgn.GetFieldRef("Rhs")?.GetFieldString("VpiValue")}");

    var asgns = rt.GetFactory(UhdmObjectType.Assignment)
        .Where(a => a.GetFieldRef("Lhs")?.Name == "rt").ToArray();
    AssertTrue(asgns.Length == 1 && asgns[0].GetFieldRef("Rhs")?.ObjectType == UhdmObjectType.Operation,
        "runtime MinTypMax lowered typ operation");
});

RunTest("unsupported_procedural_statements_fail_cleanly", () =>
{
    var cases = new (string Stmt, string ExpectedCode)[]
    {
        ("assign a[0] = b;", "VFE_UNSUPPORTED_PROCEDURAL_ASSIGN"),
        ("deassign a[0];", "VFE_UNSUPPORTED_PROCEDURAL_ASSIGN"),
        ("force a;", "VFE_MALFORMED_FORCE"),
    };
    foreach (var (stmt, expectedCode) in cases)
    {
        string src = $"module t; event ev1, ev2; logic [1:0] a; logic b; initial begin {stmt} end endmodule";
        var tree = SyntaxTree.FromText(src);
        AssertTrue(tree.Diagnostics.Count == 0, $"parse failed for {stmt}");
        var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "t" });
        AssertTrue(!res.TryGetValue(out _, out var err), $"expected error for {stmt}");
        AssertTrue(err!.Message.Contains(expectedCode), $"expected {expectedCode} for '{stmt}', got '{err.Message}'");
    }

    var evTree = SyntaxTree.FromText("module t; event ev1, ev2; logic x; initial begin -> ev1; ->> ev2; wait_order(ev1, ev2) x = 1; end endmodule");
    AssertTrue(evTree.Diagnostics.Count == 0, "event trigger/wait_order parse");
    var evRes = UhdmElaborator.ElaborateResult([evTree], new ElaborationOptions { TopModule = "t" });
    AssertTrue(evRes.TryGetValue(out var evDb, out var evErr), evErr?.Message ?? "event trigger/wait_order elaborate");
    var packed = UhdmDatabase.Load(evDb!.ToPackedBytes());
    AssertEq(packed.GetFactory(UhdmObjectType.EventStmt).Count, 2);
    AssertTrue(packed.GetFactory(UhdmObjectType.SysFuncCall).Any(c => c.Name == "vfe.event.wait_order"), "wait_order call");
});

RunTest("named_blocks_labeled_forks_and_disable_lowering", () =>
{
    string src = """
        module t;
          int res;
          task my_task();
            disable my_task;
          endtask
          initial begin
            begin : b1
              int x = 1;
              res = x;
            end : b1
            b2 : begin
              localparam int LP = 7;
              static int sx = LP;
              res = res + sx;
            end : b2
            fork : f_pre
              automatic int q_auto[$] = '{1};
              static int q_stat[$] = '{2};
              begin
                res = q_auto.size() + q_stat.size();
              end
            join : f_pre
            f2 : fork
            join_any : f2
            loop_lbl : for (int i = 0; i < 4; i++) begin : inner_blk
              if (i == 2) disable loop_lbl;
            end
            for (int k = 0; k < 2; k++) begin : p_named
              automatic int pj_auto = 5;
              res = p_named.pj_auto;
            end
            disable t.b1;
            my_task();
          end
        endmodule
        """;
    var tree = SyntaxTree.FromText(src);
    AssertTrue(tree.Diagnostics.Count == 0, "expected clean parse");
    var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), $"elab failed: {err?.Message}");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());

    var nBegins = rt.GetFactory(UhdmObjectType.NamedBegin).ToArray();
    AssertTrue(nBegins.Any(n => n.Name == "b1" && n.GetFieldString("VpiEndLabel") == "b1"), "b1 end label");
    AssertTrue(nBegins.Any(n => n.Name == "b2" && n.GetFieldString("VpiEndLabel") == "b2"), "b2 label/end label");
    AssertTrue(nBegins.Any(n => n.Name == "loop_lbl"), "non-block loop_lbl NamedBegin wrapper");

    var nForks = rt.GetFactory(UhdmObjectType.NamedFork).ToArray();
    var fPre = nForks.Single(f => f.Name == "f_pre");
    AssertTrue(fPre.GetFieldInt("VpiJoinType") == UhdmVpi.VpiJoin && fPre.GetFieldString("VpiEndLabel") == "f_pre", "f_pre join/end label");
    AssertTrue(fPre.GetFieldList("Stmts").Count == 1 && fPre.GetFieldList("Stmts")[0].ObjectType == UhdmObjectType.Begin,
        "f_pre queue initializers stay off concurrent Stmts");
    var qAuto = fPre.GetFieldList("Variables").Single(v => v.Name == "q_auto");
    var qStat = fPre.GetFieldList("Variables").Single(v => v.Name == "q_stat");
    AssertTrue(qAuto.GetFieldRef("Expr") is not null && qAuto.GetFieldBool("VpiAutomatic"), "q_auto Expr pre-spawn");
    AssertTrue(qStat.GetFieldRef("Expr") is not null && !qStat.GetFieldBool("VpiAutomatic"), "q_stat Expr static");
    var b2Node = nBegins.Single(n => n.Name == "b2");
    var sxNode = b2Node.GetFieldList("Variables").Single(v => v.Name == "sx");
    AssertTrue(sxNode.GetFieldList("Attributes").Any(a => a.Name == "vfe.static_local.1"), "sx vfe.static_local.1");

    var f2 = nForks.Single(f => f.Name == "f2");
    AssertTrue(f2.GetFieldInt("VpiJoinType") == UhdmVpi.VpiJoinAny && f2.GetFieldString("VpiEndLabel") == "f2", "f2 labeled join_any");

    var disables = rt.GetFactory(UhdmObjectType.Disable).ToArray();
    AssertTrue(disables.Length == 3, $"expected 3 disable nodes, got {disables.Length}");
    AssertTrue(disables.All(d => d.GetFieldRef("VpiExpr")?.ObjectType == UhdmObjectType.RefObj &&
        d.GetFieldRef("VpiExpr")!.GetFieldRef("Actual_group") is not null), "all disable targets resolved");

    var pjNode = nBegins.Single(n => n.Name == "p_named").GetFieldList("Variables").Single(v => v.Name == "pj_auto");
    AssertTrue(rt.GetFactory(UhdmObjectType.Assignment).Any(a =>
        a.GetFieldRef("Rhs") is { ObjectType: UhdmObjectType.RefObj } r && r.GetFieldRef("Actual_group") == pjNode),
        "p_named.pj_auto resolved to pj_auto declaration");

    var badTree = SyntaxTree.FromText("module t; initial begin disable missing_blk; end endmodule");
    var badRes = UhdmElaborator.ElaborateResult([badTree], new ElaborationOptions { TopModule = "t" });
    AssertTrue(!badRes.TryGetValue(out _, out var badErr) && badErr!.Message.Contains("VFE_UNRESOLVED_DISABLE"),
        $"expected VFE_UNRESOLVED_DISABLE, got {badErr?.Message}");

    var skipNamedTree = SyntaxTree.FromText("""
        module t;
          initial begin : top_init
            for (int i = 0; i < 2; i++) begin : outer_loop
              disable t.outer_loop;
            end
          end
        endmodule
        """);
    var skipNamedRes = UhdmElaborator.ElaborateResult([skipNamedTree], new ElaborationOptions { TopModule = "t" });
    AssertTrue(!skipNamedRes.TryGetValue(out _, out var skipNamedErr) && skipNamedErr!.Message.Contains("VFE_UNRESOLVED_DISABLE"),
        $"expected VFE_UNRESOLVED_DISABLE when skipping named ancestor, got {skipNamedErr?.Message}");
});

RunTest("constant_function_non_ansi_recursion_block_reinit_and_static_runtime_guard", () =>
{
    string src = """
        module t;
          function automatic int recurse_self;
            input int i;
            static int local_static = 10;
            automatic int local_automatic;
            if (i == 0) begin
              local_static = 0;
              recurse_self = 0;
            end else begin
              local_static = local_static + 1;
              local_automatic = local_automatic + 10;
              recurse_self = i + recurse_self(i - 1) * 2 + recurse_self(i - 1) * 3 + local_automatic;
            end
          endfunction
          function int func_const_kj_init();
            int r;
            int shadow_v = 77;
            begin
              int shadow_v = 9;
              r = shadow_v;
            end
            for (int i = 0; i < 3; i++) begin
              automatic int kj;
              automatic int kj_init = 10;
              kj = kj + 1;
              kj_init = kj_init + 1;
              r = kj_init + shadow_v - shadow_v + (kj == 1 ? 0 : 100);
            end
            return r;
          endfunction
          function static int runtime_static_inc();
            static int s = 0;
            s = s + 1;
            return s;
          endfunction
          function static int const_static_fn(int x);
            static int k = 10;
            return x + k;
          endfunction
          localparam int F3 = recurse_self(3);
          localparam int F4 = recurse_self(4);
          localparam int KJ = func_const_kj_init();
          localparam int SF = const_static_fn(5);
          int rt1, rt2;
          initial begin
            rt1 = runtime_static_inc();
            rt2 = runtime_static_inc();
          end
        endmodule
        """;
    var tree = SyntaxTree.FromText(src);
    AssertTrue(tree.Diagnostics.Count == 0, "expected clean parse");
    var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), $"elab failed: {err?.Message}");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "F3").GetFieldString("VpiValue") == "INT:348", "F3 == 348");
    AssertTrue(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "F4").GetFieldString("VpiValue") == "INT:1754", "F4 == 1754");
    AssertTrue(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "KJ").GetFieldString("VpiValue") == "INT:11", "KJ == 11");
    AssertTrue(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "SF").GetFieldString("VpiValue") == "INT:15", "SF == 15");

    var calls = rt.GetFactory(UhdmObjectType.Assignment)
        .Where(a => a.GetFieldRef("Lhs")?.Name is "rt1" or "rt2")
        .Select(a => a.GetFieldRef("Rhs"))
        .ToArray();
    AssertTrue(calls.Length == 2 && calls.All(c => c?.ObjectType == UhdmObjectType.FuncCall),
        "runtime static-local function calls must not be folded");
});

RunTest("ast_exhaustiveness_audit", () =>
{
    var syntaxAsm = typeof(StatementSyntax).Assembly;
    string[] ConcreteSubclasses(Type baseType) => syntaxAsm.GetTypes()
        .Where(t => !t.IsAbstract && t.IsSealed && baseType.IsAssignableFrom(t))
        .Select(t => t.Name)
        .OrderBy(n => n, StringComparer.Ordinal)
        .ToArray();

    var stmtClassification = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["BlockStatementSyntax"] = "supported",
        ["CaseStatementSyntax"] = "supported",
        ["CheckerInstanceStatementSyntax"] = "deferred",
        ["ConcurrentAssertionStatementSyntax"] = "supported",
        ["ConditionalStatementSyntax"] = "supported",
        ["DisableForkStatementSyntax"] = "supported",
        ["DisableStatementSyntax"] = "supported",
        ["DoWhileStatementSyntax"] = "supported",
        ["EmptyStatementSyntax"] = "supported",
        ["EventTriggerStatementSyntax"] = "diagnostic",
        ["ExpressionStatementSyntax"] = "supported",
        ["ForLoopStatementSyntax"] = "supported",
        ["ForeachLoopStatementSyntax"] = "supported",
        ["ForeverStatementSyntax"] = "supported",
        ["ImmediateAssertionStatementSyntax"] = "supported",
        ["JumpStatementSyntax"] = "supported",
        ["LoopStatementSyntax"] = "supported",
        ["ProceduralAssignStatementSyntax"] = "diagnostic_force_supported",
        ["ProceduralDeassignStatementSyntax"] = "diagnostic_release_supported",
        ["RandCaseStatementSyntax"] = "supported",
        ["RandSequenceStatementSyntax"] = "supported",
        ["ReturnStatementSyntax"] = "supported",
        ["TimingControlStatementSyntax"] = "supported",
        ["VoidCastedCallStatementSyntax"] = "supported",
        ["WaitForkStatementSyntax"] = "supported",
        ["WaitOrderStatementSyntax"] = "diagnostic",
        ["WaitStatementSyntax"] = "supported",
    };

    var exprClassification = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ArrayOrRandomizeMethodExpressionSyntax"] = "supported",
        ["AssignmentPatternExpressionSyntax"] = "supported",
        ["BadExpressionSyntax"] = "parser_error",
        ["BinaryExpressionSyntax"] = "supported",
        ["CastExpressionSyntax"] = "supported",
        ["ClassNameSyntax"] = "supported",
        ["ConcatenationExpressionSyntax"] = "supported",
        ["ConditionalExpressionSyntax"] = "supported",
        ["CopyClassExpressionSyntax"] = "supported",
        ["ElementSelectExpressionSyntax"] = "supported",
        ["EmptyIdentifierNameSyntax"] = "supported",
        ["EmptyQueueExpressionSyntax"] = "supported",
        ["EnumTypeSyntax"] = "supported",
        ["ExpressionOrDistSyntax"] = "supported_constraint",
        ["IdentifierNameSyntax"] = "supported",
        ["IdentifierSelectNameSyntax"] = "supported",
        ["ImplicitTypeSyntax"] = "supported",
        ["InsideExpressionSyntax"] = "supported",
        ["IntegerTypeSyntax"] = "supported",
        ["IntegerVectorExpressionSyntax"] = "supported",
        ["InvocationExpressionSyntax"] = "supported",
        ["KeywordNameSyntax"] = "supported",
        ["KeywordTypeSyntax"] = "supported",
        ["LiteralExpressionSyntax"] = "supported",
        ["MemberAccessExpressionSyntax"] = "supported",
        ["MinTypMaxExpressionSyntax"] = "supported",
        ["MultipleConcatenationExpressionSyntax"] = "supported",
        ["NamedTypeSyntax"] = "supported",
        ["NewArrayExpressionSyntax"] = "supported",
        ["NewClassExpressionSyntax"] = "supported",
        ["ParenthesizedExpressionSyntax"] = "supported",
        ["PostfixUnaryExpressionSyntax"] = "supported",
        ["PrefixUnaryExpressionSyntax"] = "supported",
        ["ScopedNameSyntax"] = "supported",
        ["SignedCastExpressionSyntax"] = "supported",
        ["StreamingConcatenationExpressionSyntax"] = "supported",
        ["StructUnionTypeSyntax"] = "supported",
        ["SuperNewDefaultedArgsExpressionSyntax"] = "supported",
        ["SystemNameSyntax"] = "supported",
        ["TaggedUnionExpressionSyntax"] = "deferred",
        ["TimingControlExpressionSyntax"] = "deferred",
        ["TypeReferenceSyntax"] = "supported",
        ["ValueRangeExpressionSyntax"] = "supported_inside",
        ["VirtualInterfaceTypeSyntax"] = "supported",
    };

    var primaryClassification = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["AssignmentPatternExpressionSyntax"] = "supported",
        ["ConcatenationExpressionSyntax"] = "supported",
        ["EmptyQueueExpressionSyntax"] = "supported",
        ["IntegerVectorExpressionSyntax"] = "supported",
        ["LiteralExpressionSyntax"] = "supported",
        ["MultipleConcatenationExpressionSyntax"] = "supported",
        ["ParenthesizedExpressionSyntax"] = "supported",
        ["StreamingConcatenationExpressionSyntax"] = "supported",
    };

    var memberClassification = new HashSet<string>(new[]
    {
        "AnonymousProgramSyntax", "BindDirectiveSyntax", "BinsSelectionSyntax", "CaseGenerateSyntax",
        "CheckerDataDeclarationSyntax", "CheckerDeclarationSyntax", "CheckerInstantiationSyntax", "ClassDeclarationSyntax",
        "ClassMethodDeclarationSyntax", "ClassMethodPrototypeSyntax", "ClassPropertyDeclarationSyntax", "ClockingDeclarationSyntax",
        "ClockingItemSyntax", "ConcurrentAssertionMemberSyntax", "ConditionalPathDeclarationSyntax", "ConfigDeclarationSyntax",
        "ConstraintDeclarationSyntax", "ConstraintPrototypeSyntax", "ContinuousAssignSyntax", "CoverCrossSyntax",
        "CoverageBinsSyntax", "CoverageOptionSyntax", "CovergroupDeclarationSyntax", "CoverpointSyntax",
        "DPIExportSyntax", "DPIImportSyntax", "DataDeclarationSyntax", "DefParamSyntax",
        "DefaultClockingReferenceSyntax", "DefaultDisableDeclarationSyntax", "DefaultSkewItemSyntax", "ElabSystemTaskSyntax",
        "EmptyMemberSyntax", "ExplicitAnsiPortSyntax", "ExternInterfaceMethodSyntax", "ExternModuleDeclSyntax",
        "ExternUdpDeclSyntax", "ForwardTypedefDeclarationSyntax", "FunctionDeclarationSyntax", "GenerateBlockSyntax",
        "GenerateRegionSyntax", "GenvarDeclarationSyntax", "HierarchyInstantiationSyntax", "IfGenerateSyntax",
        "IfNonePathDeclarationSyntax", "ImmediateAssertionMemberSyntax", "ImplicitAnsiPortSyntax", "LetDeclarationSyntax",
        "LibraryDeclarationSyntax", "LibraryIncludeStatementSyntax", "LocalVariableDeclarationSyntax", "LoopGenerateSyntax",
        "ModportClockingPortSyntax", "ModportDeclarationSyntax", "ModportSimplePortListSyntax", "ModportSubroutinePortListSyntax",
        "ModuleDeclarationSyntax", "NetAliasSyntax", "NetDeclarationSyntax", "NetTypeDeclarationSyntax",
        "PackageExportAllDeclarationSyntax", "PackageExportDeclarationSyntax", "PackageImportDeclarationSyntax", "ParameterDeclarationStatementSyntax",
        "PathDeclarationSyntax", "PortDeclarationSyntax", "PrimitiveInstantiationSyntax", "ProceduralBlockSyntax",
        "PropertyDeclarationSyntax", "PulseStyleDeclarationSyntax", "SequenceDeclarationSyntax", "SpecifyBlockSyntax",
        "SpecparamDeclarationSyntax", "SystemTimingCheckSyntax", "TimeUnitsDeclarationSyntax", "TypedefDeclarationSyntax",
        "UdpDeclarationSyntax", "UserDefinedNetDeclarationSyntax",
    }, StringComparer.Ordinal);

    var actualStmts = ConcreteSubclasses(typeof(StatementSyntax));
    var actualExprs = ConcreteSubclasses(typeof(ExpressionSyntax));
    var actualPrimaries = ConcreteSubclasses(syntaxAsm.GetType("Vfe.Syntax.PrimaryExpressionSyntax")!);
    var actualMembers = ConcreteSubclasses(typeof(MemberSyntax));

    AssertEq(string.Join(",", actualStmts), string.Join(",", stmtClassification.Keys.OrderBy(x => x, StringComparer.Ordinal)), "StatementSyntax coverage mismatch");
    AssertEq(string.Join(",", actualExprs), string.Join(",", exprClassification.Keys.OrderBy(x => x, StringComparer.Ordinal)), "ExpressionSyntax coverage mismatch");
    AssertEq(string.Join(",", actualPrimaries), string.Join(",", primaryClassification.Keys.OrderBy(x => x, StringComparer.Ordinal)), "PrimaryExpressionSyntax coverage mismatch");
    AssertEq(string.Join(",", actualMembers), string.Join(",", memberClassification.OrderBy(x => x, StringComparer.Ordinal)), "MemberSyntax coverage mismatch");
});

RunTest("net_alias_and_supply_nets_lowering", () =>
{
    const string okSrc = """
        supply1 unit_s1;
        module t;
          wire [31:0] a, b;
          wire [7:0] p, q, r;
          supply0 [1:0] s0;
          supply1 [127:0] s1;
          alias a = b;
          alias p = q = r;
          if (1) begin : g
            wire [3:0] gx, gy;
            supply1 [3:0] gs1;
            alias gx = gy;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(okSrc)], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "alias ok");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());

    var aliases = rt.GetFactory(UhdmObjectType.ContAssign)
        .Where(ca => ca.GetFieldString("VpiValue") == "alias")
        .ToArray();
    AssertTrue(aliases.Length == 4, $"expected 4 chained alias pairs (1+2+1), got {aliases.Length}");

    var nets = rt.GetFactory(UhdmObjectType.LogicNet).ToArray();
    var s0 = nets.Single(n => n.Name == "s0");
    var s1 = nets.Single(n => n.Name == "s1");
    var unitS1 = nets.Single(n => n.Name == "unit_s1");
    var gs1 = nets.Single(n => n.Name == "gs1");
    AssertTrue(s0.GetFieldInt("VpiNetType") == UhdmVpi.VpiSupply0, "s0 VpiSupply0");
    AssertTrue(s1.GetFieldInt("VpiNetType") == UhdmVpi.VpiSupply1, "s1 VpiSupply1");
    AssertTrue(unitS1.GetFieldInt("VpiNetType") == UhdmVpi.VpiSupply1, "unit_s1 VpiSupply1");
    AssertTrue(gs1.GetFieldInt("VpiNetType") == UhdmVpi.VpiSupply1, "gs1 VpiSupply1");

    var s1Drv = rt.GetFactory(UhdmObjectType.ContAssign)
        .Single(ca => ca.GetFieldBool("VpiNetDeclAssign") && ca.GetFieldRef("Lhs")?.Name == "s1");
    AssertTrue(s1Drv.GetFieldRef("Rhs")?.GetFieldInt("VpiSize") == 128, "wide supply1 driver width");

    foreach (var badSnippet in new[]
    {
        "wire [7:0] w8; wire [15:0] w16; alias w8 = w16;",
        "wire [7:0] a, b; alias a[3:0] = b[3:0];",
        "wire [3:0] a, b; wire [7:0] w8; alias {a, b} = w8;",
        "logic [7:0] v; wire [7:0] w; alias v = w;",
    })
    {
        var badRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText($"module t; {badSnippet} endmodule")],
            new ElaborationOptions { TopModule = "t" });
        AssertTrue(!badRes.TryGetValue(out _, out var badErr) &&
            badErr!.Message.Contains("VFE_UNSUPPORTED_NET_ALIAS"), badSnippet);
    }
});

RunTest("forward_calls_named_empty_and_dynamic_defaults", () =>
{
    const string src = """
        package P;
          function automatic int padd(int a = 10, int b = 20);
            return a + b;
          endfunction
        endpackage

        class Box;
          static int sx;
          static function int get_sx();
            return sx;
          endfunction
          function int calc(int a = 3, int b = 4);
            return a * 10 + b;
          endfunction
        endclass

        function automatic int unit_dyn(int k = Box::get_sx());
          return k + 1;
        endfunction

        module t;
          import P::*;
          typedef int str_map_t[string];
          typedef int int_q_t[$];

          // Declaration initializers calling later-declared functions.
          int fwd_q[$] = make_seq(.count(2));
          str_map_t fwd_m = make_map(.v(42));
          localparam int CF1 = f(.s(1), .j(2));
          localparam int CF2 = f(, 5);
          localparam int CF3 = P::padd(.b(7));
          localparam logic [1:0] CF_ADD2 = add_default();
          localparam logic [1:0] CF_ADDL = add_local();
          localparam logic CF_EQW = ((1'b1 + 1'b1) == 2'b10);

          function automatic logic [1:0] add_default(input logic x = 1'b1, input logic y = 1'b1);
            return x + y;
          endfunction

          function automatic logic [1:0] add_local(input logic x = 1'b1, input logic y = 1'b1);
            logic [1:0] s = x + y;
            return s;
          endfunction

          function automatic int f(int j = 1, int s = 0);
            return (j << 16) | s;
          endfunction

          function automatic int non_ansi_fn;
            input int a;
            input int b;
            return a + b;
          endfunction

          function automatic int_q_t make_seq(int count = 1, int start = 5);
            int_q_t q;
            for (int i = 0; i < count; i++) q.push_back(start + i);
            return q;
          endfunction

          function automatic str_map_t make_map(int v = 1);
            str_map_t m;
            m["k"] = v;
            return m;
          endfunction

          function automatic void side_fn(int p = 2, int q = 7);
          endfunction

          Box boxes[$];
          Box b;
          int r1, r2, r3, r4, qn;

          initial begin
            b = new;
            boxes.push_back(b);
            qn = boxes.size();
            r1 = f(.s(1), .j(2));
            r2 = f(, 1);
            r3 = unit_dyn();
            r4 = b.calc(.b(9));
            non_ansi_fn(.b(4), .a(3));
            side_fn(.q(8));
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "forward_calls");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());

    AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "CF1").GetFieldString("VpiValue"), "INT:" + ((2 << 16) | 1));
    AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "CF2").GetFieldString("VpiValue"), "INT:" + ((1 << 16) | 5));
    AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "CF3").GetFieldString("VpiValue"), "INT:17");
    AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "CF_ADD2").GetFieldString("VpiValue"), "HEX:2");
    AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "CF_ADDL").GetFieldString("VpiValue"), "HEX:2");
    AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "CF_EQW").GetFieldString("VpiValue"), "HEX:1");

    // Sequence formal count/start re-evaluated with default start = 5.
    var makeSeqCall = rt.GetFactory(UhdmObjectType.FuncCall).Single(c => c.Name == "make_seq");
    AssertTrue(makeSeqCall.GetFieldList("Tf_call_args").Count == 2, "make_seq should bind count and default start");

    // Dynamic default in unit_dyn() lowers Box::get_sx() at call site.
    var unitCall = rt.GetFactory(UhdmObjectType.FuncCall).Single(c => c.Name == "unit_dyn");
    AssertTrue(unitCall.GetFieldList("Tf_call_args").Count == 1 &&
        unitCall.GetFieldList("Tf_call_args")[0].Name.EndsWith("get_sx"), "unit_dyn dynamic default");

    // Discarded void call preserves TaskCall node kind and binds leading default p = 2.
    var sideCall = rt.GetFactory(UhdmObjectType.TaskCall).Single(c => c.Name == "side_fn");
    AssertTrue(sideCall.GetFieldList("Tf_call_args").Count == 2, "side_fn binds p and q");

    // Missing required sequence input still leaves 0 args for downstream check (missingqueue).
    const string mqSrc = "module t; function int count(input int d[$]); return d.size(); endfunction initial if (count() == 0) $finish; endmodule";
    var mqRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(mqSrc)], new ElaborationOptions { TopModule = "t" });
    AssertTrue(mqRes.TryGetValue(out var mqDb, out var mqErr), mqErr?.Message ?? "missingqueue");
    var mqCall = UhdmDatabase.Load(mqDb!.ToPackedBytes()).GetFactory(UhdmObjectType.FuncCall).Single(c => c.Name == "count");
    AssertTrue(mqCall.GetFieldList("Tf_call_args").Count == 0, "trailing omission keeps missingqueue empty");

    // Negative VFE_INVALID_CALL_ARGUMENT rejections.
    foreach (var badCall in new[]
    {
        "f(.nope(1))",
        "f(.a(1), .a(2))",
        "f(1, .a(2))",
        "f(.a(1), 2)",
        "f(1, 2, 3)",
        "f(.b(2))",
        "f(, 2)",
        "f(.a())",
    })
    {
        var badSrc = $"module t; function int f(int a, int b = 1); return a + b; endfunction int r; initial r = {badCall}; endmodule";
        var badRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(badSrc)], new ElaborationOptions { TopModule = "t" });
        AssertTrue(!badRes.TryGetValue(out _, out var badErr) &&
            badErr!.Message.Contains("VFE_INVALID_CALL_ARGUMENT"), badCall);
    }
});

RunTest("unit_storage_for_comma_imply_and_unbounded", () =>
{
    const string src = """
        int u_var = 7;
        wire [3:0] u_net = 4'd3;
        package PU;
          parameter int P_UNB = $;
        endpackage

        class UC;
          function int inc();
            u_var += 1;
            return u_var;
          endfunction
        endclass

        module t;
          import PU::*;
          parameter int M_UNB = $;
          localparam int M_SIX = 6;
          localparam int CF_FOR = cf_sum();
          localparam int UB_SZ = $bits($isunbounded(0));
          localparam logic UB_T = $isunbounded($);
          localparam logic UB_P = $isunbounded(M_UNB);
          localparam logic UB_PK = $isunbounded(PU::P_UNB);
          localparam logic UB_F = $isunbounded(M_SIX);

          function automatic int cf_sum();
            int acc = 0;
            for (bit [7:0] x = 8'd1, y = 8'd2; x < 3; x++, y++)
              acc += int'(x) + int'(y);
            return acc;
          endfunction

          UC c;
          int v;
          logic r_imp, r_iff, r_in1, r_in2, r_in3;

          initial begin
            for (int i = 0, j = 10; i < 2; i++, j += 2)
              v += i + j;
            r_imp = (1'b0 -> (1'b1));
            r_iff = (1'b0 <-> 1'b1);
            r_in1 = (v inside {[$ : 50]});
            r_in2 = (v inside {[5 : $]});
            r_in3 = (v inside {[$ : $]});
            c = new;
            v += c.inc();
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "unit_storage");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());

    var unitPkg = rt.GetFactory(UhdmObjectType.Package).Single(p => p.GetFieldBool("VpiUnit"));
    AssertTrue(unitPkg.GetFieldList("Variables").Any(v => v.Name == "u_var"), "$unit u_var on unitPkg");
    AssertTrue(unitPkg.GetFieldList("Nets").Any(n => n.Name == "u_net"), "$unit u_net on unitPkg");
    AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "CF_FOR").GetFieldString("VpiValue"), "INT:8");
    AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "UB_SZ").GetFieldString("VpiValue"), "INT:1");
    AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "UB_T").GetFieldString("VpiValue"), "HEX:1");
    AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "UB_P").GetFieldString("VpiValue"), "HEX:1");
    AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "UB_PK").GetFieldString("VpiValue"), "HEX:1");
    AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "UB_F").GetFieldString("VpiValue"), "HEX:0");

    // Both loop variables in for (bit [7:0] x=1, y=2; ...) and for (int i=0, j=10; ...) inherit their type.
    var yVar = rt.GetFactory(UhdmObjectType.ForStmt)
        .SelectMany(f => f.GetFieldList("Variables"))
        .Single(v => v.Name == "y");
    AssertTrue(yVar.GetFieldInt("VpiSize") == 8 && !yVar.GetFieldBool("VpiSigned"), "inherited y type");
    var initFor = rt.GetFactory(UhdmObjectType.ForStmt)
        .Single(f => f.GetFieldList("Variables").Any(v => v.Name == "j"));
    var jVar = initFor.GetFieldList("Variables").Single(v => v.Name == "j");
    AssertTrue(jVar.GetFieldInt("VpiSize") == 32 && jVar.GetFieldBool("VpiSigned"), "inherited j type");

    var ops = rt.GetFactory(UhdmObjectType.Operation).ToArray();
    AssertTrue(ops.Any(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiImplyOp), "VpiImplyOp emitted");
    AssertTrue(ops.Any(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiIffOp), "VpiIffOp emitted");
    // Unbounded [$:50] lowers to VpiLeOp; [5:$] lowers to VpiGeOp; [$:$] folds to constant 1'b1.
    AssertTrue(ops.Any(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiLeOp), "[$:50] VpiLeOp");
    AssertTrue(ops.Any(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiGeOp), "[5:$] VpiGeOp");
});

RunTest("forward_named_block_disable_and_for_automatic_lifetime", () =>
{
    string src = """
        module t;
          int x, y;
          initial begin
            begin : blk
              fork
                begin
                  disable begin_blk;
                end
                begin : begin_blk
                  x = 1;
                end
              join_none
            end
            disable later_blk;
            for (int i = 0; i < 3; i++) y += i;
          end
          initial begin : later_blk
            y += 10;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "forward_named_block");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());

    var beginBlk = rt.GetFactory(UhdmObjectType.NamedBegin).Single(n => n.Name == "begin_blk");
    var laterBlk = rt.GetFactory(UhdmObjectType.NamedBegin).Single(n => n.Name == "later_blk");
    var disables = rt.GetFactory(UhdmObjectType.Disable).ToArray();
    AssertEq(disables.Length, 2);
    AssertTrue(disables.Any(d => d.GetFieldRef("VpiExpr")?.GetFieldRef("Actual_group") == beginBlk),
        "forward sibling disable resolves to begin_blk");
    AssertTrue(disables.Any(d => d.GetFieldRef("VpiExpr")?.GetFieldRef("Actual_group") == laterBlk),
        "cross-initial forward disable resolves to later_blk");

    var loopVar = rt.GetFactory(UhdmObjectType.ForStmt)
        .SelectMany(f => f.GetFieldList("Variables"))
        .Single(v => v.Name == "i");
    AssertTrue(loopVar.GetFieldBool("VpiAutomatic"), "IEEE 1800 12.7.1 ForStmt variable must set VpiAutomatic");

    // Negative: skipping a named procedural ancestor under IEEE 1800 23.6 still rejects honestly.
    string skipNamed = """
        module t;
          initial begin : top_init
            for (int k = 0; k < 2; k++) begin : outer_loop
              disable t.outer_loop;
            end
          end
        endmodule
        """;
    var skipRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(skipNamed)], new ElaborationOptions { TopModule = "t" });
    AssertTrue(!skipRes.TryGetValue(out _, out var skipErr) && skipErr!.Message.Contains("VFE_UNRESOLVED_DISABLE"),
        $"expected VFE_UNRESOLVED_DISABLE skipping named ancestor, got {skipErr?.Message}");
});

RunTest("event_iff_unique0_stream_rl_and_stmt_drop_guard", () =>
{
    string src = """
        module t(input logic clk, input logic en, input logic [7:0] d,
                 input logic [3:0] a, input logic [3:0] b, input logic [64:0] w65);
          logic [7:0] q0, q1, q2, q3;
          logic [3:0] p0;
          logic [64:0] q65;
          always @(d iff en) q0 <= d;
          always @(posedge d iff en) q1 <= d;
          always @(edge d iff en) q2 <= d;
          always @(posedge clk iff en) begin
            unique0 if (en) q3 <= {<<4{a, b}};
            else if (d[0]) q3 <= 8'hff;
            unique if (en) p0 <= {<<3{4'b0001}};
            priority if (!en) q65 <= {<<1{w65}};
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "event_iff_unique0_stream_rl");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());

    var ops = rt.GetFactory(UhdmObjectType.Operation).ToArray();
    AssertEq(ops.Count(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiIffOp), 2);
    var posOps = ops.Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiPosedgeOp).ToArray();
    AssertTrue(posOps.Count(p => p.GetFieldList("Operands").Count == 2) >= 2, "posedge iff keeps Operands[1]");

    var ifStmts = rt.GetFactory(UhdmObjectType.IfStmt).ToArray();
    var ifElses = rt.GetFactory(UhdmObjectType.IfElse).ToArray();
    AssertEq(ifElses.Length, 1);
    AssertEq(ifElses[0].GetFieldInt("VpiQualifier"), UhdmVpi.VpiUniqueQualifier);
    AssertTrue(ifElses[0].GetFieldList("Attributes").Any(at => at.Name == "vfe.unique0.1"),
        "unique0 if must carry vfe.unique0.1 attribute");
    AssertEq(ifStmts.Length, 3);
    AssertTrue(ifStmts.Any(s => s.GetFieldInt("VpiQualifier") == UhdmVpi.VpiUniqueQualifier &&
        !s.GetFieldList("Attributes").Any(at => at.Name == "vfe.unique0.1")), "unique if without vfe.unique0.1");
    AssertTrue(ifStmts.Any(s => s.GetFieldInt("VpiQualifier") == UhdmVpi.VpiPriorityQualifier), "priority if qualifier");

    var rlOps = ops.Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiStreamRLOp).OrderBy(o => o.GetFieldInt("VpiSize")).ToArray();
    AssertEq(rlOps.Length, 3);
    AssertEq(rlOps[0].GetFieldInt("VpiSize"), 1L);
    AssertEq(rlOps[1].GetFieldInt("VpiSize"), 3L);
    AssertEq(rlOps[2].GetFieldInt("VpiSize"), 4L);
    AssertEq(rlOps[2].GetFieldList("Operands").Count, 2);

    // Negative: a slice size of zero is rejected with VFE_STREAM_SLICE. A string is a bit stream, whose size the running model knows.
    string bad = """
        module t(input logic [3:0] a, input logic [3:0] b);
          string s;
          logic [7:0] y, z;
          initial begin
            y = {<<0{a, b}};
            z = {<<{s}};
          end
        endmodule
        """;
    var badRes = UhdmElaborator.Elaborate(SyntaxTree.FromText(bad), new ElaborationOptions { TopModule = "t" });
    AssertEq(badRes.Database.Errors.Count, 1);
    AssertTrue(badRes.Database.Errors.All(e => e.Contains("VFE_STREAM_SLICE")),
        $"expected VFE_STREAM_SLICE errors, got: {string.Join("; ", badRes.Database.Errors)}");
});

RunTest("impure_inside_inline_assign_and_lhs_stream", () =>
{
    string src = """
        module t;
          int calls;
          function logic [3:0] next_sub(input logic [3:0] v);
            calls = calls + 1;
            return v;
          endfunction
          logic r1, r2;
          logic [7:0] a, b, c;
          logic [3:0] dout, dout2;
          initial begin
            calls = 0;
            r1 = next_sub(4'b1010) inside {4'b0000, [4'd1:4'd5], 4'b10??};
            r2 = next_sub(4'd2) inside {[$:4'd5], [4'd8:$]};
            b = (a = 8'd7);
            c = (a += 8'd3);
            {<< 3 {dout}} = 5'b00001;
            {>> {dout2}} = 5'b01101;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "impure_inside_inline_assign_and_lhs_stream");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());

    var ops = rt.GetFactory(UhdmObjectType.Operation).ToArray();
    var insides = ops.Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiInsideOp).ToArray();
    AssertEq(insides.Length, 2);
    AssertEq(rt.GetFactory(UhdmObjectType.FuncCall).Count(c => c.GetFieldString("VpiName") == "next_sub"), 2);

    var r1Ops = insides[0].GetFieldList("Operands");
    AssertEq(r1Ops.Count, 4);
    AssertEq(r1Ops[0].ObjectType, UhdmObjectType.FuncCall);
    AssertEq(r1Ops[2].ObjectType, UhdmObjectType.Range);
    AssertTrue(r1Ops[2].GetFieldRef("Left_expr") != null && r1Ops[2].GetFieldRef("Right_expr") != null, "bounded range bounds");

    var r2Ops = insides[1].GetFieldList("Operands");
    AssertEq(r2Ops.Count, 3);
    AssertTrue(r2Ops[1].GetFieldRef("Left_expr") == null && r2Ops[1].GetFieldRef("Right_expr") != null, "[$:5] range bounds");
    AssertTrue(r2Ops[2].GetFieldRef("Left_expr") != null && r2Ops[2].GetFieldRef("Right_expr") == null, "[8:$] range bounds");

    var inlineAssigns = ops.Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiAssignmentOp).ToArray();
    AssertEq(inlineAssigns.Length, 2);
    AssertEq(inlineAssigns[0].GetFieldList("Operands")[0].Name, "a");
    AssertEq(inlineAssigns[1].GetFieldList("Operands")[1].GetFieldInt("VpiOpType"), (long)UhdmVpi.VpiAddOp);

    var asgns = rt.GetFactory(UhdmObjectType.Assignment).ToArray();
    var rlLhs = asgns.Single(s => s.GetFieldRef("Lhs")?.ObjectType == UhdmObjectType.Operation &&
        s.GetFieldRef("Lhs")!.GetFieldInt("VpiOpType") == UhdmVpi.VpiStreamRLOp);
    AssertEq(rlLhs.GetFieldRef("Lhs")!.GetFieldInt("VpiSize"), 3L);
    AssertEq(rlLhs.GetFieldRef("Lhs")!.GetFieldList("Operands").Single().Name, "dout");

    var lrLhs = asgns.Single(s => s.GetFieldRef("Lhs")?.ObjectType == UhdmObjectType.Operation &&
        s.GetFieldRef("Lhs")!.GetFieldInt("VpiOpType") == UhdmVpi.VpiStreamLROp);
    AssertEq(lrLhs.GetFieldRef("Lhs")!.GetFieldInt("VpiSize"), 1L);
    AssertEq(lrLhs.GetFieldRef("Lhs")!.GetFieldList("Operands").Single().Name, "dout2");
});

RunTest("wave230_langext_macro_and_timescale", () =>
{
    var opts = new ParseOptions
    {
        ExtensionLanguages = new Dictionary<string, (LanguageVersion, KeywordVersion)>(StringComparer.OrdinalIgnoreCase)
        {
            [".v"] = (LanguageVersion.V1364_2005, KeywordVersion.V1364_2001),
            [".sv"] = (LanguageVersion.V1800_2017, KeywordVersion.V1800_2017),
        },
    };
    AssertEq(opts.ForFile("legacy/foo.v").InitialKeywordVersion, KeywordVersion.V1364_2001);
    AssertEq(opts.ForFile("modern/bar.sv").InitialKeywordVersion, KeywordVersion.V1800_2017);

    string ppSrc = """
        `define EMPTY
        `define SOMEP(x) pre_``x
        `define REC(x) `REC(x)
        `define STR(x) `"x`"
        module m;
          int XXE_``EMPTY;
          int XYS_``SOMEP(foo);
          string s1 = `STR(hello `UNDEFINED world);
          string s2 = `REC(1);
        endmodule
        """;
    var tree = SyntaxTree.FromText(ppSrc, "pp.sv");
    var members = tree.Root is CompilationUnitSyntax cu ? cu.Members.Items : [];
    AssertTrue(members.Any(m => m is ModuleDeclarationSyntax), "preprocessed module");

    string tsSrc = """
        module t;
          timeunit 1s;
          timeprecision 1ms;
          time d = 2ms;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(tsSrc, "ts.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "timescale 1s");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var topMod = rt.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules").Single();
    AssertEq(topMod.GetFieldInt("VpiTimeUnit"), 0L);
    AssertEq(topMod.GetFieldInt("VpiTimePrecision"), -3L);
    AssertTrue(topMod.GetFieldList("Attributes").Any(a => a.Name == "vfe.timescale.1" && a.GetFieldString("VpiValue") == "0/-3"), "vfe.timescale.1");

    var badTs = UhdmElaborator.ElaborateResult([SyntaxTree.FromText("module bad; timeunit 1ms; timeprecision 1s; endmodule", "badts.sv")],
        new ElaborationOptions { TopModule = "bad" });
    AssertTrue(!badTs.TryGetValue(out _, out var tsErr) && tsErr!.Message.Length > 0, "precision > unit error");
});

RunTest("wave230_pkg_unit_vars_and_mixed_string_struct", () =>
{
    string src = """
        typedef int u_t;
        int u_var = 9;
        function automatic int u_fn(int x); return x + 1; endfunction
        package p;
          int pvar = 41;
          typedef struct {
            string a, b;
            struct {
              bit a, b;
            } has;
          } strings;
        endpackage
        module t;
          u_t x;
          p::strings stct;
          initial begin
            x = $unit::u_fn($unit::u_var) + p::pvar;
            stct.a = "hello";
            stct.has.a = 1'b1;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "pkg_struct.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "pkg/struct");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.RefObj).Any(r => r.Name == "p::pvar" && r.GetFieldRef("Actual_group") != null), "p::pvar ref");
    AssertTrue(rt.GetFactory(UhdmObjectType.FuncCall).Any(c => c.Name == "u_fn" && c.GetFieldRef("Function") != null), "$unit::u_fn call");
    AssertEq(rt.GetFactory(UhdmObjectType.PartSelect).Count, 0);
    var paths = rt.GetFactory(UhdmObjectType.HierPath).Select(h => h.Name).ToArray();
    AssertTrue(paths.Contains("stct.a") && paths.Contains("stct.has.a"), "mixed struct HierPath preserved");
});

RunTest("wave230_gates_udp_and_const_p_struct", () =>
{
    string src = """
        primitive udp_mux2(z, a, b, sel);
          output z;
          input a, b, sel;
          table
            ? 1 1 : 1;
            0 0 x \
                  : 0 ;
          endtable
        endprimitive
        module t;
          typedef struct packed { int f, s; } s_t;
          parameter s_t S = '{f: 10, s: 20};
          parameter string SS = $sformatf(">%p<", S);
          string out_s;
          initial out_s = SS;
          function integer infofunc();
            $info("%p", S);
            return 0;
          endfunction
          localparam integer RV = infofunc();
          logic a, b, sel, g_y, n_y, b_y, en, u_y;
          and g1(g_y, a, b);
          not n1(n_y, a);
          bufif1 bf1(b_y, a, en);
          udp_mux2(u_y, a, b, sel);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "gates_udp.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "gates/udp");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(rt.GetFactory(UhdmObjectType.UdpDefn).Count, 1);
    AssertEq(rt.GetFactory(UhdmObjectType.Udp).Count, 1);
    AssertEq(rt.GetFactory(UhdmObjectType.Gate).Count, 3);
    AssertTrue(rt.GetFactory(UhdmObjectType.Constant).Any(c => c.GetFieldString("VpiValue") == "STRING:>'{f:10, s:20}<"), "const %p struct");
});

RunTest("virtual_interface_modport_preserves_metadata", () =>
{
    const string src = """
        interface Bus;
          logic [7:0] data;
          modport slave(input data);
        endinterface
        module t;
          Bus b();
          virtual Bus.slave v;
          initial v = b;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "vif_mp.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "vif modport");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var v = rt.GetFactory(UhdmObjectType.LogicVar).Single(x => x.Name == "v");
    var its = v.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
    AssertEq(its.ObjectType, UhdmObjectType.InterfaceTypespec);
    AssertEq(its.GetFieldBool("VpiIsModPort"), true);
    AssertEq(its.GetFieldString("VpiDefName"), "Bus");
    AssertEq(its.Name, "Bus.slave");
});

RunTest("bits_of_record_array_and_multidim_selects", () =>
{
    const string src = """
        typedef struct {
          bit [7:0] prefix;
          logic [15:0] data[-2:1];
          bit [7:0] tag;
        } up_t;
        typedef struct {
          int code;
          bit flag;
          byte payload[5:2];
        } packet_t;
        module t;
          up_t b;
          localparam packet_t copy = '{29, 1'b1, '{7, -4, 0, 43}};
          bit [3:0][7:0] pv;
          logic [7:0] u2[2][3];
          localparam int b_data_all = $bits(b.data);
          localparam int b_data_elem = $bits(b.data[0]);
          localparam int b_data_slice = $bits(b.data[-1:1]);
          localparam int b_data_bit = $bits(b.data[0][3]);
          localparam int b_tag_bit = $bits(b.tag[0]);
          localparam int b_tag_slice = $bits(b.tag[7:4]);
          localparam int copy_elem = $bits(copy.payload[4]);
          localparam int pv_elem = $bits(pv[0]);
          localparam int pv_slice = $bits(pv[2:1]);
          localparam int u2_row = $bits(u2[0]);
          localparam int u2_slice = $bits(u2[0:1]);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "bits_rec.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "bits rec");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "t" || m.Name == "top.t");
    string ParamVal(string name) => top.GetFieldList("Param_assigns")
        .Single(p => p.GetFieldRef("Lhs")?.Name == name)
        .GetFieldRef("Rhs")!.GetFieldString("VpiValue");
    AssertEq(ParamVal("b_data_all"), "INT:64");
    AssertEq(ParamVal("b_data_elem"), "INT:16");
    AssertEq(ParamVal("b_data_slice"), "INT:48");
    AssertEq(ParamVal("b_data_bit"), "INT:1");
    AssertEq(ParamVal("b_tag_bit"), "INT:1");
    AssertEq(ParamVal("b_tag_slice"), "INT:4");
    AssertEq(ParamVal("copy_elem"), "INT:8");
    AssertEq(ParamVal("pv_elem"), "INT:8");
    AssertEq(ParamVal("pv_slice"), "INT:16");
    AssertEq(ParamVal("u2_row"), "INT:24");
    AssertEq(ParamVal("u2_slice"), "INT:48");
});

RunTest("untyped_int_localparam_arithmetic_stays_integral", () =>
{
    const string src = """
        module t;
          localparam SIZE = 64 * 1024;
          localparam WIDTH = 10;
          localparam LP = WIDTH * 2;
          localparam REAL_P = 1 / ((400 * 1e6) * (1e-12));
          reg [31:0] ram[(SIZE/4)-1:0];
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "int_lp.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "int_lp");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "t" || m.Name == "top.t");
    UhdmNode ParamRhs(string name) => top.GetFieldList("Param_assigns")
        .Single(p => p.GetFieldRef("Lhs")?.Name == name)
        .GetFieldRef("Rhs")!;
    AssertEq(ParamRhs("SIZE").GetFieldInt("VpiConstType"), UhdmVpi.VpiIntConst);
    AssertEq(ParamRhs("SIZE").GetFieldString("VpiValue"), "INT:65536");
    AssertEq(ParamRhs("LP").GetFieldInt("VpiConstType"), UhdmVpi.VpiIntConst);
    AssertEq(ParamRhs("LP").GetFieldString("VpiValue"), "INT:20");
    AssertEq(ParamRhs("REAL_P").GetFieldInt("VpiConstType"), UhdmVpi.VpiRealConst);
    AssertEq(ParamRhs("REAL_P").GetFieldString("VpiValue"), "REAL:2500");
    var ram = rt.GetFactory(UhdmObjectType.ArrayVar).Single(a => a.Name == "ram");
    AssertEq(ram.GetFieldList("Ranges").Count, 1);
});

RunTest("typename_sysfunc_lowers_to_string_const_without_crash", () =>
{
    const string src = """
        module t;
          typedef logic [7:0] my_t;
          string s1, s2, s3;
          initial begin
            s1 = $typename(int);
            s2 = $typename(logic [7:0]);
            s3 = {$typename(my_t), "!"};
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "tn.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "typename");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var constVals = rt.GetFactory(UhdmObjectType.Constant)
        .Where(c => c.GetFieldInt("VpiConstType") == UhdmVpi.VpiStringConst)
        .Select(c => c.GetFieldString("VpiValue"))
        .ToList();
    AssertTrue(constVals.Contains("STRING:int"), "expected STRING:int");
    AssertTrue(constVals.Count(v => v == "STRING:logic[7:0]") >= 2, "expected STRING:logic[7:0]");
});

RunTest("delay_1step_and_intra_assignment_timing_controls", () =>
{
    const string src = """
        module t(input clk, input [7:0] d);
          logic [7:0] a, b, c;
          initial begin
            #1step;
            a <= #5 d;
            b = #2 d;
            c <= @(posedge clk) d;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "timing.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "timing");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.DelayControl).Any(dc => dc.GetFieldString("VpiDelay") == "#1step"), "expected #1step DelayControl");
    var asgns = rt.GetFactory(UhdmObjectType.Assignment).ToList();
    AssertTrue(asgns.Any(x => x.GetFieldRef("Lhs")?.Name == "a" && !x.GetFieldBool("VpiBlocking") &&
        x.GetFieldRef("Delay_control")?.GetFieldString("VpiDelay") == "#5"), "expected a <= #5 d Delay_control");
    AssertTrue(asgns.Any(x => x.GetFieldRef("Lhs")?.Name == "b" && x.GetFieldBool("VpiBlocking") &&
        x.GetFieldRef("Delay_control")?.GetFieldString("VpiDelay") == "#2"), "expected b = #2 d Delay_control");
    AssertTrue(asgns.Any(x => x.GetFieldRef("Lhs")?.Name == "c" && !x.GetFieldBool("VpiBlocking") &&
        x.GetFieldRef("Event_control") != null), "expected c <= @(posedge clk) d Event_control");

    const string repeated = """
        module t(input clk, input d);
          logic q;
          initial q <= repeat(2) @(posedge clk) d;
        endmodule
        """;
    AssertTrue(UhdmElaborator.ElaborateResult([SyntaxTree.FromText(repeated, "rep.sv")], new ElaborationOptions { TopModule = "t" })
        .TryGetValue(out var counted, out _), "repeat (n) @(event) as an intra-assignment control is legal (9.4.5)");
    AssertTrue(counted!.GetFactory(UhdmObjectType.Assignment).Single().GetFieldRef("Event_control") is not null, "expected the event of the repeat");
});

RunTest("config_top_single_and_multitop_resolution", () =>
{
    const string src = """
        module m1; endmodule
        module m2; endmodule
        config cfg_single;
          design m2;
        endconfig
        config cfg_multi;
          design work.m1 m2;
        endconfig
        config cfg_missing;
          design work.nope;
        endconfig
        """;
    var single = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "cfg.sv")], new ElaborationOptions { TopModule = "cfg_single" });
    AssertTrue(single.TryGetValue(out var db1, out var e1), e1?.Message ?? "cfg_single");
    var rt1 = UhdmDatabase.Load(db1!.ToPackedBytes());
    AssertEq(string.Join(",", rt1.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules").Select(m => m.Name)), "m2");

    var multi = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "cfg.sv")], new ElaborationOptions { TopModule = "cfg_multi" });
    AssertTrue(multi.TryGetValue(out var db2, out var e2), e2?.Message ?? "cfg_multi");
    var rt2 = UhdmDatabase.Load(db2!.ToPackedBytes());
    AssertEq(string.Join(",", rt2.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules").Select(m => m.Name)), "m1,m2");

    var missing = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "cfg.sv")], new ElaborationOptions { TopModule = "cfg_missing" });
    AssertTrue(missing.IsError, "expected error for missing module in config");
});

RunTest("modport_export_task_binds_and_restricts_by_entry_name", () =>
{
    const string src = """
        interface bus_if;
          logic [7:0] data;
          modport provider(output data, export task send(input logic [7:0] val));
          modport consumer(input data, import task send(input logic [7:0] val));
        endinterface
        module driver(bus_if.provider port);
          task port.send(input logic [7:0] val);
            port.data = val;
          endtask
        endmodule
        module t;
          bus_if bif();
          driver drv(.port(bif.provider));
          initial bif.consumer.send(8'hAB);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "mp_exp.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "mp_exp");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var call = rt.GetFactory(UhdmObjectType.TaskCall).Single(c => c.Name == "send");
    AssertEq(call.GetFieldRef("Task")?.Name, "send");
    AssertEq(call.GetFieldRef("Task")?.Parent?.DefName, "work@driver", "the call reaches the body in the exporting module");
});

RunTest("const_power_ieee_width_signedness_and_runtime_op_preserved", () =>
{
    const string src = """
        module t;
          localparam [67:0] P68 = 68'he_12345678_9abcdef0 ** 68'h3;
          localparam [67:0] P68Z = 68'he_12345678_9abcdef0 ** 68'h5_6789abcd_ef012345;
          localparam [3:0] PNEG_U = -4'd1 ** -4'sd2;
          localparam signed [7:0] PNEG_E = -8'sh1 ** -8'sh2;
          localparam signed [7:0] PNEG_O = -8'sh1 ** -8'sh3;
          logic [63:0] wide_rt;
          initial wide_rt = 2 ** 40;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "pow.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "pow");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "t");
    string ParamVal(string n) => top.GetFieldList("Param_assigns")
        .Single(p => p.GetFieldRef("Lhs")?.Name == n)
        .GetFieldRef("Rhs")!.GetFieldString("VpiValue");
    AssertEq(ParamVal("P68").ToLowerInvariant(), "hex:cee3cb96ce96cf000");
    AssertEq(ParamVal("P68Z"), "HEX:0");
    AssertEq(ParamVal("PNEG_U"), "HEX:0");
    AssertEq(ParamVal("PNEG_E"), "INT:1");
    AssertEq(ParamVal("PNEG_O"), "INT:-1");
    AssertTrue(rt.GetFactory(UhdmObjectType.Operation).Any(op => op.GetFieldInt("VpiOpType") == UhdmVpi.VpiPowerOp),
        "expected runtime 2 ** 40 to remain VpiPowerOp instead of folding to 32-bit");
});

RunTest("interface_port_unpacked_array_uses_interface_param_scope", () =>
{
    const string src = """
        interface genbus_if #(parameter DSIZE = 2, parameter NMASTERS = 3, parameter DMSB = (DSIZE << 3) - 1) (input logic clk);
          logic [DMSB:0] m_sdata[1:NMASTERS];
          modport master(input clk, m_sdata);
        endinterface
        module cpu(genbus_if.master dbus);
        endmodule
        module t(input logic clk);
          genbus_if #(.NMASTERS(2)) dbus(.clk(clk));
          cpu u(.dbus(dbus.master));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "if_dim.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "if_dim");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var arr = rt.GetFactory(UhdmObjectType.ArrayVar).Single(a => a.Name == "dbus.m_sdata");
    AssertEq(arr.GetFieldList("Ranges").Count, 1);
});

RunTest("interface_call_named_and_positional_args_binding", () =>
{
    const string src = """
        interface bus_if;
          function automatic int combine(input int a, input int b, input int c = 100);
            return a * 10 + b + c;
          endfunction
          modport m(import combine);
        endinterface
        module consumer(bus_if.m b, output int y1, output int y2);
          always_comb begin
            y1 = b.combine(.b(3), .a(2));
            y2 = b.combine(4, .c(5), .b(6));
          end
        endmodule
        module t(output int y1, output int y2);
          bus_if b();
          consumer u(.b(b.m), .y1(y1), .y2(y2));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "if_named.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "if_named");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var calls = rt.GetFactory(UhdmObjectType.FuncCall).Where(c => c.Name == "combine").ToList();
    AssertEq(calls.Count, 2);
    AssertEq(calls[0].GetFieldList("Tf_call_args").Count, 3);
    AssertEq(calls[1].GetFieldList("Tf_call_args").Count, 3);
});

RunTest("output_variable_port_initializers_ansi_and_nonansi", () =>
{
    const string src = """
        module sub_ansi(output reg [1:0] tied = 2'b10);
        endmodule
        module sub_nonansi(tied);
          output reg [3:0] tied = 4'b1010;
        endmodule
        module t(output wire [1:0] a, output wire [3:0] b);
          sub_ansi u1(.tied(a));
          sub_nonansi u2(.tied(b));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "out_init.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "out_init");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var u1 = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "u1");
    var u2 = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "u2");
    AssertTrue(u1.GetFieldList("Variables").Single(v => v.Name == "tied").GetFieldRef("Expr") != null, "ANSI output reg init missing");
    AssertTrue(u2.GetFieldList("Variables").Single(v => v.Name == "tied").GetFieldRef("Expr") != null, "non-ANSI output reg init missing");
});

RunTest("packed_param_1d_nonzero_and_ascending_selects", () =>
{
    const string src = """
        module t;
          parameter [39:8] T14 = 32'h00_1234_56;
          parameter [8:39] TASC = 32'h00_1234_56;
          localparam [8:0] S1 = T14[24:16];
          localparam [7:0] S2 = TASC[24:31];
          localparam logic B1 = T14[12];
          localparam logic B2 = TASC[39];
          logic [8:0] rt1;
          initial rt1 = T14[24:16];
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "p1d.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "p1d");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "t");
    string ParamVal(string n) => top.GetFieldList("Param_assigns")
        .Single(p => p.GetFieldRef("Lhs")?.Name == n)
        .GetFieldRef("Rhs")!.GetFieldString("VpiValue");
    AssertEq(ParamVal("S1"), "HEX:34");
    AssertEq(ParamVal("S2"), "HEX:34");
    AssertEq(ParamVal("B1"), "HEX:1");
    AssertEq(ParamVal("B2"), "HEX:0");
});

RunTest("clocking_input_skew_explicit_and_default_annotation", () =>
{
    const string src = """
        module t;
          bit clk, a, b, c;
          clocking cb1 @(posedge clk);
            input #0 a;
            input b;
          endclocking
          clocking cb2 @(posedge clk);
            default input #0;
            input c;
          endclocking
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "cb_skew.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "cb_skew");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var cbs = rt.GetFactory(UhdmObjectType.ClockingBlock).ToDictionary(c => c.Name);
    string Skew(string cbName, string ioName) =>
        cbs[cbName].GetFieldList("Clocking_io_decls").Single(i => i.Name == ioName)
            .GetFieldRef("Input_skew")!.GetFieldString("VpiDelay");
    AssertEq(Skew("cb1", "a"), "#0");
    AssertEq(Skew("cb1", "b"), "#1step");
    AssertEq(Skew("cb2", "c"), "#0");
});

RunTest("four_state_parameter_preserves_xz_literal_and_case_eq", () =>
{
    const string src = """
        module t;
          parameter XX = 2'bXX;
          parameter YY = XX;
          initial if (XX === 0 || YY === 2'bZZ) $stop;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "p4s.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "p4s");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "t");
    var assigns = top.GetFieldList("Param_assigns").ToDictionary(p => p.GetFieldRef("Lhs")!.Name);
    foreach (var pname in new[] { "XX", "YY" })
    {
        var rhs = assigns[pname].GetFieldRef("Rhs")!;
        AssertTrue(rhs.GetFieldString("VpiValue").Contains("xx", StringComparison.OrdinalIgnoreCase), $"{pname} value={rhs.GetFieldString("VpiValue")}");
        AssertEq(rhs.GetFieldInt("VpiSize"), 2L);
    }
    var caseEqOps = rt.GetFactory(UhdmObjectType.Operation).Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiCaseEqOp).ToList();
    AssertTrue(caseEqOps.Any(op => op.GetFieldList("Operands").Any(x => x.ObjectType == UhdmObjectType.RefObj && x.Name == "XX")),
        "expected VpiCaseEqOp to preserve RefObj to XX");
});

RunTest("wave232_out_of_order_body_params_and_signed_implicit_typespec", () =>
{
    const string src = """
        module t;
          localparam A = B + 1;
          localparam B = 4;
          localparam signed S = 4'h9;
          localparam [15:5] P = 11'h1ac;
          localparam logic [7:0] W = 8'h34;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w232_p.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w232_p");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "t");
    var assigns = top.GetFieldList("Param_assigns").ToDictionary(p => p.GetFieldRef("Lhs")!.Name);
    AssertEq(assigns["A"].GetFieldRef("Rhs")!.GetFieldString("VpiValue"), "INT:5");
    var sParam = assigns["S"].GetFieldRef("Lhs")!;
    AssertEq(sParam.GetFieldInt("VpiSize"), 4L);
    AssertEq(sParam.GetFieldBool("VpiSigned"), true);
    var pParam = assigns["P"].GetFieldRef("Lhs")!;
    var pRanges = pParam.GetFieldList("Ranges");
    if (pRanges.Count == 0 && pParam.GetFieldRef("Typespec") is { } pts)
    {
        var actualPts = pts.ObjectType == UhdmObjectType.RefTypespec ? (pts.GetFieldRef("Actual_typespec") ?? pts) : pts;
        pRanges = actualPts.GetFieldList("Ranges");
    }
    AssertTrue(pRanges.Count == 1, "expected [15:5] range on P");
    AssertEq(pRanges[0].GetFieldRef("Left_expr")!.GetFieldString("VpiValue"), "UINT:15");
    AssertEq(pRanges[0].GetFieldRef("Right_expr")!.GetFieldString("VpiValue"), "UINT:5");
});

RunTest("wave232_nansi_port_and_function_formal_refinement", () =>
{
    const string src = """
        module sub(a);
          int a;
          output a;
          function real myabs;
            input num;
            real num;
            myabs = (num < 0.0) ? -num : num;
          endfunction
          initial a = int'(myabs(-3.5));
        endmodule
        module t;
          int v;
          sub u(.a(v));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w232_nansi.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w232_nansi");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var sub = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "u");
    var fn = sub.GetFieldList("Task_funcs").Single(f => f.Name == "myabs");
    var io = fn.GetFieldList("Io_decls").Single(d => d.Name == "num");
    var ioTs = io.GetFieldRef("Typespec")!;
    if (ioTs.ObjectType == UhdmObjectType.RefTypespec) ioTs = ioTs.GetFieldRef("Actual_typespec") ?? ioTs;
    AssertEq(ioTs.ObjectType, UhdmObjectType.RealTypespec);
});

RunTest("wave232_const_real_call_type_compare_cast_width_and_clocking_output_skew", () =>
{
    const string src = """
        module child;
          parameter real HZ = 2.5;
        endmodule
        module t;
          child c1();
          function automatic real dbl(real x);
            return (x < 0.0) ? -x * 2.0 : x * 2.0;
          endfunction
          localparam real R = dbl(-2.5);
          localparam bit SAME = (type(int) == type(int));
          localparam bit DIFF = (type(int) == type(logic [7:0]));
          localparam int SH = int'(1'b1 << 3);
          initial if (c1.HZ != 2.5) $stop;
          bit clk, d1, d2;
          clocking cb @(posedge clk);
            default output #4;
            output d1;
            output #0 d2;
          endclocking
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w232_misc.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w232_misc");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "t");
    var assigns = top.GetFieldList("Param_assigns").ToDictionary(p => p.GetFieldRef("Lhs")!.Name);
    AssertEq(assigns["R"].GetFieldRef("Rhs")!.GetFieldString("VpiValue"), "REAL:5");
    AssertTrue(assigns["SAME"].GetFieldRef("Rhs")!.GetFieldString("VpiValue").EndsWith(":1"));
    AssertTrue(assigns["DIFF"].GetFieldRef("Rhs")!.GetFieldString("VpiValue").EndsWith(":0"));
    AssertEq(assigns["SH"].GetFieldRef("Rhs")!.GetFieldString("VpiValue"), "INT:8");
    var eqOps = rt.GetFactory(UhdmObjectType.Operation).Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiNeqOp).ToList();
    AssertTrue(eqOps.Any(op => op.GetFieldList("Operands").Any(x => x.ObjectType == UhdmObjectType.Constant && x.GetFieldString("VpiValue") == "REAL:2.5")),
        "expected c1.HZ to fold to REAL:2.5 in procedural comparison");
    var cb = rt.GetFactory(UhdmObjectType.ClockingBlock).Single(c => c.Name == "cb");
    var ios = cb.GetFieldList("Clocking_io_decls").ToDictionary(i => i.Name);
    AssertEq(ios["d1"].GetFieldRef("Output_skew")!.GetFieldString("VpiDelay"), "#4");
    AssertEq(ios["d2"].GetFieldRef("Output_skew")!.GetFieldString("VpiDelay"), "#0");
});

RunTest("wave232_real_parameter_overrides_named_and_unparenthesized", () =>
{
    const string src = """
        module mod #(parameter real HZ = 0.0);
          initial if (HZ != 123.45) $stop;
        endmodule
        module mreal;
          parameter real REAL = 99.99;
          initial if (REAL != 1.2) $stop;
        endmodule
        module t;
          mod #(.HZ(123.45)) u1();
          mreal #1.2 u2();
          initial if (u1.HZ != 123.45) $stop;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w232_rparam.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w232_rparam");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var u1 = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "u1");
    var u2 = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "u2");
    AssertEq(u1.GetFieldList("Param_assigns").Single(p => p.GetFieldRef("Lhs")!.Name == "HZ").GetFieldRef("Rhs")!.GetFieldString("VpiValue"), "REAL:123.45");
    AssertEq(u2.GetFieldList("Param_assigns").Single(p => p.GetFieldRef("Lhs")!.Name == "REAL").GetFieldRef("Rhs")!.GetFieldString("VpiValue"), "REAL:1.2");
});

RunTest("wave232_clocking_skew_evaluates_macro_and_param", () =>
{
    const string src = """
        `define TEST_IN_SKEW 2
        `define TEST_OUT_SKEW 6
        module t;
          bit clk, a, b;
          clocking cb @(posedge clk);
            input #`TEST_IN_SKEW a;
            output #`TEST_OUT_SKEW b;
          endclocking
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w232_cbskew.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w232_cbskew");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var ios = rt.GetFactory(UhdmObjectType.ClockingBlock).Single(c => c.Name == "cb").GetFieldList("Clocking_io_decls").ToDictionary(i => i.Name);
    AssertEq(ios["a"].GetFieldRef("Input_skew")!.GetFieldString("VpiDelay"), "#2");
    AssertEq(ios["b"].GetFieldRef("Output_skew")!.GetFieldString("VpiDelay"), "#6");
});

RunTest("wave232_negative_select_bounds_preserve_signedness", () =>
{
    const string src = """
        module t;
          logic [-10:-17] sel1;
          logic [3:0] a, b;
          assign a = sel1[-13:-16];
          assign b = sel1[-16 +: 4];
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w232_negsel.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w232_negsel");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var ps = rt.GetFactory(UhdmObjectType.PartSelect).Single();
    AssertEq(ps.GetFieldRef("Left_range")!.GetFieldString("VpiValue"), "INT:-13");
    AssertEq(ps.GetFieldRef("Right_range")!.GetFieldString("VpiValue"), "INT:-16");
    var ips = rt.GetFactory(UhdmObjectType.IndexedPartSelect).Single();
    AssertEq(ips.GetFieldRef("Base_expr")!.GetFieldString("VpiValue"), "INT:-16");
});

RunTest("wave232_unpacked_struct_fixed_array_members_wrap_array_typespec", () =>
{
    const string src = """
        module t;
          typedef struct { bit [31:0] subarr[4]; } arr_str_t;
          typedef struct {
            string txt;
            struct {
              bit m0;
              bit [7:0] arr[2][3];
              arr_str_t str[5];
            } sub;
          } struct_t;
          struct_t s1;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w232_ustruct.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w232_ustruct");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var members = rt.GetFactory(UhdmObjectType.TypespecMember).ToDictionary(m => m.Name, m => m);
    UhdmNode Unwrap(UhdmNode n) => n.ObjectType == UhdmObjectType.RefTypespec ? n.GetFieldRef("Actual_typespec")! : n;
    var arrOuter = Unwrap(members["arr"].GetFieldRef("Typespec")!);
    AssertEq(arrOuter.ObjectType, UhdmObjectType.ArrayTypespec);
    AssertEq(arrOuter.GetFieldList("Ranges").Single().GetFieldRef("Right_expr")!.GetFieldString("VpiValue"), "UINT:1");
    var arrInner = Unwrap(arrOuter.GetFieldRef("Elem_typespec")!);
    AssertEq(arrInner.ObjectType, UhdmObjectType.ArrayTypespec);
    AssertEq(arrInner.GetFieldList("Ranges").Single().GetFieldRef("Right_expr")!.GetFieldString("VpiValue"), "UINT:2");
    var strArr = Unwrap(members["str"].GetFieldRef("Typespec")!);
    AssertEq(strArr.ObjectType, UhdmObjectType.ArrayTypespec);
    AssertEq(strArr.GetFieldList("Ranges").Single().GetFieldRef("Right_expr")!.GetFieldString("VpiValue"), "UINT:4");
});

RunTest("wave232_unit_pkg_import_const_concat_lhs_and_packed_struct_array_swap", () =>
{
    const string src = """
        package testpackage;
          localparam PARAM = 1024 >> 3;
        endpackage
        import testpackage::*;
        module t;
          typedef struct packed { logic [7:0] data; } type_t;
          typedef type_t [1:0] flist;
          localparam flist PLIST = {8'd4, 8'd8};
          localparam P128 = f_package();
          localparam [15:0] PSEL = f_concat_sel(16'h4321);
          localparam flist PARR = f_list_swap_2(PLIST);
          function integer f_package();
            return PARAM;
          endfunction
          function [15:0] f_concat_sel(input [15:0] in);
            reg [3:0] tmp1, tmp2, tmp3, tmp4;
            {tmp4, tmp3, tmp2, tmp1} = in;
            f_concat_sel = {tmp1, tmp2, tmp3, tmp4};
          endfunction
          function flist f_list_swap_2(input flist in_list);
            f_list_swap_2[0].data = in_list[1].data;
            f_list_swap_2[1].data = in_list[0].data;
          endfunction
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w232_fconst.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w232_fconst");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "t");
    var assigns = top.GetFieldList("Param_assigns").ToDictionary(p => p.GetFieldRef("Lhs")!.Name);
    AssertEq(assigns["P128"].GetFieldRef("Rhs")!.GetFieldString("VpiValue"), "INT:128");
    AssertEq(assigns["PSEL"].GetFieldRef("Rhs")!.GetFieldString("VpiValue"), "HEX:1234");
    string HexNorm(string v) => v.StartsWith("HEX:", StringComparison.Ordinal) ? "HEX:" + v[4..].TrimStart('0') : v;
    AssertEq(HexNorm(assigns["PLIST"].GetFieldRef("Rhs")!.GetFieldString("VpiValue")), "HEX:408");
    AssertEq(HexNorm(assigns["PARR"].GetFieldRef("Rhs")!.GetFieldString("VpiValue")), "HEX:804");
});

RunTest("wave233_pure_int_ternary_param_stays_integral", () =>
{
    const string src = """
        module sub #(parameter OCODEWIDTH = 1) (output wire [((OCODEWIDTH-1 < 1) ? 1 : OCODEWIDTH-1)-1:0] w);
          localparam CODEWIDTH = OCODEWIDTH - 1;
          localparam SCODEWIDTH = (CODEWIDTH < 1) ? 1 : CODEWIDTH;
          wire [SCODEWIDTH-1:0] leftN;
          assign w = leftN;
        endmodule
        module t;
          wire [1:0] o;
          sub #(.OCODEWIDTH(3)) u (.w(o));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w233_tern.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w233_tern");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var sub = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "u");
    var pa = sub.GetFieldList("Param_assigns").Single(p => p.GetFieldRef("Lhs")!.Name == "SCODEWIDTH");
    var rhs = pa.GetFieldRef("Rhs")!;
    AssertTrue(rhs.GetFieldInt("VpiConstType") != UhdmVpi.VpiRealConst, "SCODEWIDTH must not be RealConst");
    AssertTrue(rhs.GetFieldString("VpiValue") is "UINT:2" or "INT:2", $"expected SCODEWIDTH=2 got {rhs.GetFieldString("VpiValue")}");
    var leftN = sub.GetFieldList("Nets").Single(n => n.Name == "leftN");
    AssertEq(leftN.GetFieldInt("VpiSize"), 2);
});

RunTest("wave233_clocking_inout_emits_vpi_inout_and_skews", () =>
{
    const string src = """
        module t;
          logic clk, bar;
          clocking cb @(posedge clk);
            inout bar;
          endclocking
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w233_cbio.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w233_cbio");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "t");
    var cb = top.GetFieldList("Clocking_blocks").Single();
    var bar = cb.GetFieldList("Clocking_io_decls").Single(i => i.Name == "bar");
    AssertEq(bar.GetFieldInt("VpiDirection"), UhdmVpi.VpiInout);
    AssertEq(bar.GetFieldRef("Input_skew")!.GetFieldString("VpiDelay"), "#1step");
    AssertEq(bar.GetFieldRef("Output_skew")!.GetFieldString("VpiDelay"), "#0");
});

RunTest("wave233_type_compare_int_plus_decimal_literal", () =>
{
    const string src = """
        module t;
          initial begin
            automatic int value1 = 7;
            automatic int value2 = 13;
            integer iv;
            if (type(value1 + value2) != type(value2 + 18)) $stop;
            if (type(int) == type(integer)) $stop;
            if (type(value1) == type(iv)) $stop;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w233_type.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w233_type");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "t");
    var init = top.GetFieldList("Process").Single();
    var stmts = init.GetFieldRef("Stmt")!.GetFieldList("Stmts");
    var ifs = stmts.Where(s => s.ObjectType == UhdmObjectType.IfStmt).ToList();
    AssertTrue(ifs.Count == 3, $"expected 3 IfStmt, got {ifs.Count} in [{string.Join(", ", stmts.Select(s => s.ObjectType))}]");
    AssertEq(ifs[0].GetFieldRef("VpiCondition")!.GetFieldString("VpiValue"), "UINT:0");
    AssertEq(ifs[1].GetFieldRef("VpiCondition")!.GetFieldString("VpiValue"), "UINT:0");
    AssertEq(ifs[2].GetFieldRef("VpiCondition")!.GetFieldString("VpiValue"), "UINT:0");
});

RunTest("wave233_multidim_packed_struct_member_inner_nonzero_range", () =>
{
    const string src = """
        module t;
          typedef struct packed {
            logic [3:2] a;
            logic [5:4][3:2] b;
          } ab_t;
          ab_t ab;
          initial begin
            ab.b[5][2] = 1'b1;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w233_mdps.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w233_mdps");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "t");
    var init = top.GetFieldList("Process").Single();
    var stmt = init.GetFieldRef("Stmt")!;
    if (stmt.ObjectType == UhdmObjectType.Begin) stmt = stmt.GetFieldList("Stmts").Single();
    var lhs = stmt.GetFieldRef("Lhs")!;
    AssertEq(lhs.ObjectType, UhdmObjectType.PartSelect);
    AssertEq(lhs.GetFieldRef("Left_range")!.GetFieldString("VpiValue"), "UINT:0");
    AssertEq(lhs.GetFieldRef("Right_range")!.GetFieldString("VpiValue"), "UINT:0");
    var mid = lhs.GetFieldRef("Actual_group")!;
    AssertEq(mid.ObjectType, UhdmObjectType.PartSelect);
    AssertEq(mid.GetFieldRef("Left_range")!.GetFieldString("VpiValue"), "UINT:3");
    AssertEq(mid.GetFieldRef("Right_range")!.GetFieldString("VpiValue"), "UINT:2");
    var outer = mid.GetFieldRef("Actual_group")!;
    AssertEq(outer.ObjectType, UhdmObjectType.HierPath);
    AssertEq(string.Join(".", outer.GetFieldList("Path_elems").Select(e => e.Name)), "ab.b");
});

RunTest("wave234_string_methods_no_parens", () =>
{
    const string src = """
        module t;
          string s, u, l;
          initial begin
            s = "bAr";
            u = s.toupper;
            l = s.tolower;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w234_str.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w234_str");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var calls = rt.GetFactory(UhdmObjectType.MethodFuncCall).Select(c => c.Name).ToHashSet();
    AssertTrue(calls.Contains("toupper"), "expected MethodFuncCall toupper");
    AssertTrue(calls.Contains("tolower"), "expected MethodFuncCall tolower");
});

RunTest("wave234_static_class_function_no_parens", () =>
{
    const string src = """
        class Foo;
          static int m_v;
          static function int get_v();
            return m_v;
          endfunction
        endclass
        module t;
          initial begin
            int v;
            v = Foo::get_v;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w234_cls.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w234_cls");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var fc = rt.GetFactory(UhdmObjectType.FuncCall).FirstOrDefault(c => c.Name.EndsWith("get_v", StringComparison.Ordinal));
    AssertTrue(fc is not null, "expected FuncCall for Foo::get_v");
    AssertTrue(fc!.GetFieldRef("Function") is not null, "expected Function ref on Foo::get_v");
});

RunTest("wave234_virtual_interface_function_no_parens", () =>
{
    const string src = """
        interface intf;
          int status;
          function int get_status;
            return status;
          endfunction
        endinterface
        class cls;
          virtual intf i;
          function int get_status;
            return i.get_status;
          endfunction
        endclass
        module t;
          intf intf0();
          cls c;
          initial begin
            c = new();
            c.i = intf0;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w234_vif.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w234_vif");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var mc = rt.GetFactory(UhdmObjectType.MethodFuncCall).FirstOrDefault(c => c.Name == "get_status");
    AssertTrue(mc is not null, "expected MethodFuncCall get_status");
});

RunTest("wave236_package_const_struct_typespec", () =>
{
    const string src = """
        package pkg;
          typedef struct packed {
            logic [3:0] msk;
            logic [3:0] dat;
          } STR_t;
        endpackage
        package csr_pkg;
          typedef pkg::STR_t reg_t;
          localparam reg_t REG_RST = 8'h34;
        endpackage
        module t;
          logic [3:0] out;
          initial out = csr_pkg::REG_RST.msk;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w236_pkg_dot.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w236_pkg_dot");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    // Since wave 247 a member of a constant package struct folds to its value.
    AssertEq(rt.GetFactory(UhdmObjectType.HierPath).Count(), 0);
    var rhs = rt.GetFactory(UhdmObjectType.Assignment).Single().GetFieldRef("Rhs");
    AssertTrue(rhs is { ObjectType: UhdmObjectType.Constant }, $"expected folded Constant RHS, got {rhs?.ObjectType}");
    AssertEq(rhs!.GetFieldInt("VpiSize"), 4L);
    AssertEq(rhs.GetFieldString("VpiValue"), "HEX:3");
});

RunTest("wave236_inferred_disable_uses_default", () =>
{
    const string src = """
        module t (input clk, input rst, input a);
          default disable iff (rst);
          a1: assert property (@(posedge clk) disable iff ($inferred_disable) a);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w236_dis.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w236_dis");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var asrt = rt.GetFactory(UhdmObjectType.AssertStmt).FirstOrDefault();
    var pspec = asrt?.GetFieldRef("VpiProperty");
    var dis = pspec?.GetFieldRef("VpiDisableCondition");
    AssertTrue(dis is { ObjectType: UhdmObjectType.RefObj, Name: "rst" }, "expected $inferred_disable to lower to rst");
});

RunTest("wave236_function_local_params", () =>
{
    const string src = """
        module sub #(parameter WIDTH = 4) ();
          function automatic [WIDTH-1:0] orer(input [WIDTH-1:0] inp);
            parameter MASK_W = WIDTH - 2;
            localparam [MASK_W-1:0] MASK = '1;
            return inp | MASK;
          endfunction
          logic [WIDTH-1:0] out;
          initial out = orer(4'b1000);
        endmodule
        module t;
          sub #(.WIDTH(4)) s4();
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w236_fnparam.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w236_fnparam");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var refs = rt.GetFactory(UhdmObjectType.RefObj).Where(r => r.Name == "MASK").ToList();
    AssertTrue(refs.Count == 0, "expected localparam MASK to fold to a constant inside function body");
});

RunTest("wave236_packed_array_typedef_signedness", () =>
{
    const string src = """
        module t;
          typedef logic signed [2:0] named_t;
          typedef named_t [1:0] named_named_t;
          named_named_t [1:0] v;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w236_psign.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w236_psign");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var lv = rt.GetFactory(UhdmObjectType.LogicVar).FirstOrDefault(v => v.Name == "v");
    AssertTrue(lv is not null && !lv.GetFieldBool("VpiSigned"), "outer packed array of signed typedef must be unsigned per IEEE 1800-2023 7.4.1");
});

RunTest("wave236_package_class_shadows_dollar_unit_and_type_param", () =>
{
    const string src = """
        class Foo;
          int u;
        endclass
        package Pkg;
          parameter type T = int;
          T pv;
          Foo handle_before;
          class Foo;
            int x;
          endclass
        endpackage
        module t;
          import Pkg::*;
          initial begin
            pv = 7;
            handle_before = new;
            handle_before.x = pv;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w236_pkg_cls.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w236_pkg_cls");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var pkg = rt.GetFactory(UhdmObjectType.Package).FirstOrDefault(p => p.Name == "Pkg");
    AssertTrue(pkg is not null, "expected Pkg package");
    var hb = pkg!.GetFieldList("Variables").FirstOrDefault(v => v.Name == "handle_before");
    AssertTrue(hb is not null, "expected handle_before in Pkg");
    var cts = hb!.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
    var cdef = cts?.GetFieldRef("Class_defn");
    AssertTrue(cdef is not null && cdef.GetFieldString("VpiFullName").Contains("Pkg::Foo"),
        $"expected handle_before to resolve to Pkg::Foo, got {cdef?.GetFieldString("VpiFullName")}");
});

RunTest("wave236_typename_typed_associative_array", () =>
{
    const string src = """
        module t;
          int aa[string];
          localparam string TN = $typename(aa);
          // String parameters fold at each use and have no node of their own.
          initial $display("%s", TN);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w236_tn_aa.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w236_tn_aa");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var tn = rt.GetFactory(UhdmObjectType.Parameter).FirstOrDefault(p => p.Name == "TN")
             ?? rt.GetFactory(UhdmObjectType.ParamAssign).Select(pa => pa.GetFieldRef("Lhs")).FirstOrDefault(p => p?.Name == "TN");
    var val = rt.GetFactory(UhdmObjectType.Constant)
        .Select(c => c.GetFieldString("VpiValue"))
        .FirstOrDefault(v => v.StartsWith("STRING:") && v.Contains("int"));
    AssertTrue(val is not null && val.Contains("[string]"), $"expected $typename(aa) to contain [string], got {val ?? "<null>"} (param={tn?.Name})");
});

RunTest("wave236_static_class_func_sequence_local_init", () =>
{
    const string src = """
        class Cls;
          static function int get_q[$]();
            int q[$];
            q.push_back(42);
            return q;
          endfunction
          static function int run();
            int local_q[$] = Cls::get_q();
            return local_q[0];
          endfunction
        endclass
        module t;
          int out;
          initial out = Cls::run();
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w236_st_q.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w236_st_q");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var assigns = rt.GetFactory(UhdmObjectType.Assignment)
        .Where(a => a.GetFieldRef("Lhs")?.Name == "local_q").ToList();
    AssertTrue(assigns.Count >= 1, "expected local_q initializer assignment in Cls::run");
});

RunTest("wave236_function_implicit_return_redeclaration", () =>
{
    const string src = """
        class Base;
          virtual function string other();
            string other = "a";
            other = {other, "b"};
          endfunction
        endclass
        module t;
          Base b;
          string s;
          initial begin
            b = new;
            s = b.other();
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w236_ret_redecl.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w236_ret_redecl");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var fn = rt.GetFactory(UhdmObjectType.Function).FirstOrDefault(f => f.Name == "other");
    AssertTrue(fn is not null, "expected function other");
    var retVar = fn!.GetFieldRef("Return");
    AssertTrue(retVar is { ObjectType: UhdmObjectType.StringVar }, "expected StringVar Return");
    var dupVars = fn.GetFieldList("Variables").Where(v => v.Name == "other").ToList();
    AssertTrue(dupVars.Count == 0 || (dupVars.Count == 1 && ReferenceEquals(dupVars[0], retVar)),
        "expected no shadowing duplicate local variable 'other' in Variables");
});

RunTest("wave236_default_disable_iff_forward_and_decl_scope", () =>
{
    const string src = """
        module t (input clk, input rst_decl, input a);
          a1: assert property (@(posedge clk) disable iff ($inferred_disable) a);
          if (1) begin : inner
            logic rst_decl;
            assign rst_decl = 1'b0;
          end
          default disable iff (rst_decl);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w236_dis_scope.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w236_dis_scope");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).First(m => m.Name == "t");
    var topRst = top.GetFieldList("Variables").Concat(top.GetFieldList("Nets")).FirstOrDefault(v => v.Name == "rst_decl");
    var asrt = rt.GetFactory(UhdmObjectType.AssertStmt).FirstOrDefault();
    var dis = asrt?.GetFieldRef("VpiProperty")?.GetFieldRef("VpiDisableCondition");
    AssertTrue(dis is { ObjectType: UhdmObjectType.RefObj, Name: "rst_decl" } &&
               topRst is not null && ReferenceEquals(dis.GetFieldRef("Actual_group"), topRst),
        "expected forward default disable iff ($inferred_disable) to bind rst_decl in its declaration scope");
});

RunTest("wave236_header_param_type_inheritance", () =>
{
    const string src = """
        module m #(parameter byte signed A = -1, B = -2) ();
          logic signed [15:0] out;
          initial out = B;
        endmodule
        module t;
          m u();
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w236_p_inherit.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w236_p_inherit");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var pB = rt.GetFactory(UhdmObjectType.Parameter).FirstOrDefault(p => p.Name == "B");
    AssertTrue(pB is not null && pB.GetFieldInt("VpiSize") == 8 && pB.GetFieldBool("VpiSigned"),
        $"expected B to inherit byte signed (8-bit signed), got size={pB?.GetFieldInt("VpiSize")} signed={pB?.GetFieldBool("VpiSigned")}");
});

RunTest("wave236_const_array_slice_and_const_func_arg", () =>
{
    const string src = """
        module t;
          localparam int ARR[0:3] = '{10, 20, 30, 40};
          function automatic int pick_hi(input int a[3:0]);
            return a[3];
          endfunction
          localparam int HI = pick_hi(ARR);
          int sl[0:1];
          initial sl = ARR[1:2];
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w236_const_arr.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w236_const_arr");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var asgn = rt.GetFactory(UhdmObjectType.Assignment).FirstOrDefault(a => a.GetFieldRef("Lhs")?.Name == "sl");
    var rhs = asgn?.GetFieldRef("Rhs");
    AssertTrue(rhs is { ObjectType: UhdmObjectType.Operation } && rhs.GetFieldInt("VpiOpType") == UhdmVpi.VpiAssignmentPatternOp,
        $"expected ARR[1:2] to lower to VpiAssignmentPatternOp, got {rhs?.ObjectType}/{rhs?.GetFieldInt("VpiOpType")}");
    var pHi = rt.GetFactory(UhdmObjectType.Parameter).FirstOrDefault(p => p.Name == "HI");
    AssertTrue(pHi is not null && pHi.GetFieldString("VpiValue").Contains("10"),
        $"expected HI == 10 per IEEE 1800-2023 7.6 left-to-right binding, got {pHi?.GetFieldString("VpiValue")}");
});

RunTest("wave237_packed_struct_outer_dims", () =>
{
    const string src = """
        module t;
          typedef struct packed { logic [4:0] data; } [15:0] w_t;
          localparam int B = $bits(w_t);
          w_t x;
          initial x = '0;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w237_pstruct.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w237_pstruct");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var pB = rt.GetFactory(UhdmObjectType.Parameter).FirstOrDefault(p => p.Name == "B");
    AssertTrue(pB is not null && pB.GetFieldString("VpiValue").Contains("80"),
        $"expected B == 80, got {pB?.GetFieldString("VpiValue")}");
    var vX = rt.GetFactory(UhdmObjectType.LogicVar).FirstOrDefault(v => v.Name == "x");
    AssertTrue(vX is not null && vX.GetFieldInt("VpiSize") == 80 && !vX.GetFieldBool("VpiSigned"),
        $"expected unsigned 80-bit LogicVar x, got size={vX?.GetFieldInt("VpiSize")} signed={vX?.GetFieldBool("VpiSigned")}");
});

RunTest("wave237_class_struct_typedef_and_static_array_queries", () =>
{
    const string src = """
        virtual class C #(parameter type T = logic, parameter SIZE = 1);
          typedef logic [SIZE-1:0] t_vector;
          typedef T t_array[SIZE-1:0];
          typedef struct {
            t_vector m0[2*SIZE-1:0];
            t_array m1;
          } t_struct;
        endclass
        module t(input int dim);
          logic [5:2][7:2] arr_dsc;
          C #(bit, 4)::t_struct s0;
          int sz0, sz1, lf;
          initial begin
            sz0 = $size(s0.m0);
            sz1 = $size(s0.m1);
            lf = $left(arr_dsc, dim);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w237_cstruct.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w237_cstruct");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var asgns = rt.GetFactory(UhdmObjectType.Assignment).ToArray();
    var rSz0 = asgns.FirstOrDefault(a => a.GetFieldRef("Lhs")?.Name == "sz0")?.GetFieldRef("Rhs");
    var rSz1 = asgns.FirstOrDefault(a => a.GetFieldRef("Lhs")?.Name == "sz1")?.GetFieldRef("Rhs");
    var rLf = asgns.FirstOrDefault(a => a.GetFieldRef("Lhs")?.Name == "lf")?.GetFieldRef("Rhs");
    AssertTrue(rSz0 is not null && rSz0.GetFieldString("VpiValue").Contains("8"), $"expected sz0==8, got {rSz0?.GetFieldString("VpiValue")}");
    AssertTrue(rSz1 is not null && rSz1.GetFieldString("VpiValue").Contains("4"), $"expected sz1==4, got {rSz1?.GetFieldString("VpiValue")}");
    AssertTrue(rLf is { ObjectType: UhdmObjectType.Operation } && rLf.GetFieldInt("VpiOpType") == UhdmVpi.VpiConditionOp,
        $"expected runtime $left(arr_dsc, dim) to lower to VpiConditionOp mux, got {rLf?.ObjectType}/{rLf?.GetFieldInt("VpiOpType")}");
});

RunTest("wave237_integer_queue_typedef_return_and_multidim_fixed_return", () =>
{
    const string src = """
        module t;
          typedef integer iq_t[$];
          typedef int arr_t[1:0][3:0];
          function automatic iq_t f_iq();
            iq_t q;
            return q;
          endfunction
          function automatic arr_t valarr();
            return '{'{1,2,3,4}, '{5,6,7,8}};
          endfunction
          int data[1:0][3:0];
          initial data[0] = '{1,2,3,4};
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w237_retarr.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w237_retarr");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var fIq = rt.GetFactory(UhdmObjectType.Function).FirstOrDefault(f => f.Name == "f_iq");
    var iqTs = fIq?.GetFieldRef("Return")?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
    AssertTrue(iqTs is { ObjectType: UhdmObjectType.ArrayTypespec } && iqTs.GetFieldInt("VpiArrayType") == UhdmVpi.VpiQueueArray,
        $"expected f_iq Return ArrayTypespec VpiQueueArray, got {iqTs?.ObjectType}/{iqTs?.GetFieldInt("VpiArrayType")}");
    var fArr = rt.GetFactory(UhdmObjectType.Function).FirstOrDefault(f => f.Name == "valarr");
    var arrTs = fArr?.GetFieldRef("Return")?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
    AssertTrue(arrTs is { ObjectType: UhdmObjectType.ArrayTypespec } &&
               arrTs.GetFieldInt("VpiArrayType") == UhdmVpi.VpiStaticArray &&
               arrTs.GetFieldList("Ranges").Count == 2,
        $"expected valarr Return 2-range ArrayTypespec, got {arrTs?.ObjectType} ranges={arrTs?.GetFieldList("Ranges").Count}");
    // A literal row store at module scope is one store per element. The leftmost
    // item goes to the declared left bound, so 1 lands in data[0][3].
    var stores = string.Join(",", rt.GetFactory(UhdmObjectType.Assignment)
        .Where(a => a.GetFieldRef("Lhs") is { ObjectType: UhdmObjectType.BitSelect, Name: "data" })
        .Select(a => $"{a.GetFieldRef("Lhs")!.GetFieldRef("VpiIndex")!.GetFieldString("VpiValue")}={a.GetFieldRef("Rhs")!.GetFieldString("VpiValue")}"));
    AssertEq(stores, "UINT:3=INT:1,UINT:2=INT:2,UINT:1=INT:3,UINT:0=INT:4");
});

RunTest("wave237_uninstantiated_virtual_interface_all_interfaces", () =>
{
    const string src = """
        interface QBus(input logic k);
          logic data;
        endinterface
        class cls;
          virtual QBus vif1;
          function void foo(virtual QBus vif2);
            vif2.data = 1;
          endfunction
        endclass
        module t;
          cls bar;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w237_vif.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w237_vif");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var design = rt.GetFactory(UhdmObjectType.Design).FirstOrDefault();
    var qbus = design?.GetFieldList("AllInterfaces").FirstOrDefault(i => i.Name == "QBus");
    AssertTrue(qbus is { ObjectType: UhdmObjectType.InterfaceInst }, "expected InterfaceInst QBus in Design.AllInterfaces");
    AssertTrue(qbus!.GetFieldList("Variables").Any(v => v.Name == "data"), "expected variable data on prototype QBus");
});

RunTest("wave238_parenless_string_vif_class_methods", () =>
{
    const string src = """
        interface intf;
          int status;
          function int get_status;
            return status;
          endfunction
        endinterface
        class cls;
          virtual intf i;
          function int get_status;
            return i.get_status;
          endfunction
        endclass
        class Foo;
          static int m_v;
          static function int get_v();
            get_v = m_v;
          endfunction
        endclass
        module t;
          string s;
          cls c;
          int v;
          initial begin
            s = "bAr";
            s = s.toupper;
            s = s.tolower;
            v = c.get_status;
            v = Foo::get_v;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w238_noparen.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w238_noparen");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var mcalls = rt.GetFactory(UhdmObjectType.MethodFuncCall).ToList();
    AssertTrue(mcalls.Any(m => m.Name == "toupper"), "expected MethodFuncCall toupper");
    AssertTrue(mcalls.Any(m => m.Name == "tolower"), "expected MethodFuncCall tolower");
    AssertTrue(mcalls.Count(m => m.Name == "get_status") >= 2, "expected MethodFuncCall get_status for vif and class");
    AssertTrue(rt.GetFactory(UhdmObjectType.FuncCall).Any(f => f.Name.EndsWith("get_v", StringComparison.Ordinal)),
        "expected FuncCall Foo::get_v");
});

RunTest("wave238_foreach_this_field_and_fixed_ref_formal", () =>
{
    const string src = """
        class Cls;
          int m_counters[4];
          function void build();
            foreach (this.m_counters[i]) begin
              m_counters[i] = i;
            end
          endfunction
        endclass
        module t;
          Cls c;
          task fun_array(ref int af[2], const ref int cf[2]);
            af[0] = cf[1];
          endtask
          initial begin
            int ra[2];
            int ca[2];
            fun_array(ra, ca);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w238_fe_ref.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w238_fe_ref");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ForStmt).Any(), "expected ForStmt from foreach (this.m_counters[i])");
    AssertTrue(!rt.GetFactory(UhdmObjectType.MethodFuncCall).Any(m => m.Name == "size"),
        "expected static bounds on foreach (this.m_counters[i]), not .size()");
    var fun = rt.GetFactory(UhdmObjectType.Task).FirstOrDefault(t => t.Name == "fun_array");
    var ios = fun?.GetFieldList("Io_decls") ?? [];
    AssertTrue(ios.Count == 2, $"expected 2 Io_decls on fun_array, got {ios.Count}");
    foreach (var io in ios)
    {
        var ts = io.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
        AssertTrue(ts is { ObjectType: UhdmObjectType.ArrayTypespec } &&
                   ts.GetFieldInt("VpiArrayType") == UhdmVpi.VpiStaticArray &&
                   ts.GetFieldList("Ranges").Count == 1,
            $"expected static ArrayTypespec with 1 range on {io.Name}, got {ts?.ObjectType}");
    }
});

RunTest("wave238_stream_unpacked_fixed_and_bitstream_cast", () =>
{
    const string src = """
        module t;
          typedef bit bit_q_t[$];
          initial begin
            automatic logic [1:0] src_2[3] = '{2'b10, 2'b10, 2'b10};
            automatic logic [7:0] dst_2;
            automatic logic [7:0] src_3 = 8'hA5;
            automatic logic [27:0] dst_3;
            automatic byte unsigned p[$];
            automatic bit_q_t bit_q;
            dst_2 = {<<{src_2}};
            dst_3 = {>>{src_3}};
            bit_q = bit_q_t'(4'he);
            bit_q = bit_q_t'({<<{p}});
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w238_stream.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w238_stream");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var ops = rt.GetFactory(UhdmObjectType.Operation).ToList();
    AssertTrue(ops.Any(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiStreamRLOp &&
                            o.GetFieldList("Attributes").Any(a => a.Name == "vfe.stream_unpacked.1")),
        "expected VpiStreamRLOp with vfe.stream_unpacked.1 for fixed array src_2");
    AssertTrue(ops.Any(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiStreamLROp),
        "expected preserved VpiStreamLROp for dst_3 = {>>{src_3}}");
    var qCasts = ops.Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiCastOp &&
                                o.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec") is { ObjectType: UhdmObjectType.ArrayTypespec } ats &&
                                ats.GetFieldInt("VpiArrayType") == UhdmVpi.VpiQueueArray).ToList();
    AssertTrue(qCasts.Count >= 2, $"expected at least 2 queue bit-stream VpiCastOp nodes, got {qCasts.Count}");
});

RunTest("wave239_interface_array_param_and_param_vif", () =>
{
    const string src = """
        interface Bus #(parameter int W = 1, X = 2);
          logic [W-1:0] data;
        endinterface
        interface BusTyped #(parameter type T = logic);
          T data;
        endinterface
        typedef struct packed { logic x; } my_logic_t;
        module sub (Bus intf_array[1:0]);
          int out_x;
          initial out_x = intf_array[0].X;
        endmodule
        module t;
          Bus #(6, 3) intf1 ();
          virtual Bus #(6, 3) vintf1 = intf1;
          Bus intf2 ();
          virtual Bus #(.W(1), .X(2)) vintf2 = intf2;
          BusTyped #(my_logic_t) intf3 ();
          virtual BusTyped #(my_logic_t) vintf3 = intf3;
          Bus #(4, 7) arr[1:0] ();
          sub u_sub (.intf_array(arr));
          int x1, x2;
          initial begin
            x1 = vintf1.X;
            x2 = vintf2.X;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w239_vif.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w239_vif");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).First(m => m.Name == "t");
    var v1 = top.GetFieldList("Variables").First(v => v.Name == "vintf1");
    var v2 = top.GetFieldList("Variables").First(v => v.Name == "vintf2");
    var v3 = top.GetFieldList("Variables").First(v => v.Name == "vintf3");
    string d1 = v1.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldString("VpiDefName") ?? "";
    string d2 = v2.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldString("VpiDefName") ?? "";
    string d3 = v3.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldString("VpiDefName") ?? "";
    AssertTrue(d1.StartsWith("Bus__", StringComparison.Ordinal) && d1 != d2,
        $"expected distinct specialized VpiDefName for Bus #(6,3) vs Bus #(1,2), got '{d1}' and '{d2}'");
    AssertTrue(d3.StartsWith("BusTyped__", StringComparison.Ordinal),
        $"expected specialized VpiDefName for BusTyped #(my_logic_t), got '{d3}'");
    var ifc1 = top.GetFieldList("Modules").First(m => m.Name == "intf1");
    AssertTrue((ifc1.GetFieldString("VpiDefName") ?? "").EndsWith(d1, StringComparison.Ordinal),
        $"expected intf1 VpiDefName to match vintf1 '{d1}', got '{ifc1.GetFieldString("VpiDefName")}'");
    var consts = rt.GetFactory(UhdmObjectType.Constant).Select(c => c.GetFieldString("VpiValue")).ToHashSet();
    AssertTrue(consts.Contains("INT:3") && consts.Contains("INT:2") && consts.Contains("INT:7"),
        "expected vintf1.X==3, vintf2.X==2, and intf_array[0].X==7 to fold to constants");
});

RunTest("wave239_checker_instantiation_scope", () =>
{
    const string src = """
        `timescale 1ns / 10ps
        checker CHK();
          function void f();
            $display("ok");
          endfunction
        endchecker
        module t;
          CHK chk();
          initial begin
            chk.f();
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w239_chk.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w239_chk");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).First(m => m.Name == "t");
    var chk = top.GetFieldList("Modules").FirstOrDefault(m => m.Name == "chk");
    AssertTrue(chk is not null && chk.GetFieldList("Task_funcs").Any(tf => tf.Name == "f"),
        "expected instantiated checker scope 'chk' with function 'f'");
});

RunTest("wave239_queue_in_unpacked_struct_and_vif_array_typedef", () =>
{
    const string src = """
        interface A;
          logic sig;
        endinterface
        typedef virtual A a_t;
        typedef a_t a_array_t[3];
        module t;
          typedef struct { int b[$]; } st_t;
          st_t res;
          a_array_t g;
          A a[3] ();
          initial begin
            res.b.push_back(42);
            g = a;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w239_qst.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w239_qst");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var sts = rt.GetFactory(UhdmObjectType.StructTypespec).First(s => !s.GetFieldBool("VpiPacked"));
    var bMem = sts.GetFieldList("Members").First(m => m.Name == "b");
    var bTs = bMem.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
    AssertTrue(bTs?.ObjectType == UhdmObjectType.ArrayTypespec && bTs.GetFieldInt("VpiArrayType") == UhdmVpi.VpiQueueArray,
        "expected unpacked struct member b[$] to emit ArrayTypespec(VpiQueueArray)");
    var gVar = rt.GetFactory(UhdmObjectType.ArrayVar).First(v => v.Name == "g");
    var gElemTs = gVar.GetFieldList("Variables").First().GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
    AssertTrue(gElemTs?.ObjectType == UhdmObjectType.InterfaceTypespec,
        "expected virtual interface array g to preserve InterfaceTypespec on element");
});

RunTest("wave240_genblk_per_scope", () =>
{
    const string src = """
        module One;
          wire one = 1'b1;
        endmodule
        module t;
          generate
            begin : namedif2
              if (1'b1)
                One ifcell2 ();
            end
          endgenerate
          generate
            begin : casecheck
              case (1'b1)
                1'b1: One casecell10 ();
              endcase
            end
          endgenerate
          genvar i;
          generate
            begin : genfor
              for (i = 0; i < 2; i = i + 1)
                One cellfor20 ();
            end
          endgenerate
          wire w1 = namedif2.genblk1.ifcell2.one;
          wire w2 = casecheck.genblk1.casecell10.one;
          wire w3 = genfor.genblk1[0].cellfor20.one;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w240_genblk.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w240_genblk");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.GenScope).Any(g => g.GetFieldString("VpiFullName") == "t.namedif2.genblk1"),
        "expected t.namedif2.genblk1");
    AssertTrue(rt.GetFactory(UhdmObjectType.GenScope).Any(g => g.GetFieldString("VpiFullName") == "t.casecheck.genblk1"),
        "expected t.casecheck.genblk1");
    AssertTrue(rt.GetFactory(UhdmObjectType.GenScope).Any(g => g.GetFieldString("VpiFullName") == "t.genfor.genblk1[0]"),
        "expected t.genfor.genblk1[0]");
});

RunTest("wave240_const_array_whole_port", () =>
{
    const string src = """
        parameter int HwDataAttr[1] = '{1};
        package p;
          parameter int PkgArr[2] = '{7, 9};
        endpackage
        module sub1(input int region_attrs_i[1]);
        endmodule
        module sub2(input int arr_i[2]);
        endmodule
        module t;
          sub1 u1(.region_attrs_i(HwDataAttr));
          sub2 u2(.arr_i(p::PkgArr));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w240_constarr.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w240_constarr");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var ports = rt.GetFactory(UhdmObjectType.Port).ToList();
    var p1 = ports.First(p => p.Name == "region_attrs_i").GetFieldRef("High_conn");
    var p2 = ports.First(p => p.Name == "arr_i").GetFieldRef("High_conn");
    AssertTrue(p1?.ObjectType == UhdmObjectType.Operation && p1.GetFieldInt("VpiOpType") == UhdmVpi.VpiAssignmentPatternOp &&
        p1.GetFieldList("Operands").Count == 1,
        "expected HwDataAttr port binding to lower to 1-element VpiAssignmentPatternOp");
    AssertTrue(p2?.ObjectType == UhdmObjectType.Operation && p2.GetFieldInt("VpiOpType") == UhdmVpi.VpiAssignmentPatternOp &&
        p2.GetFieldList("Operands").Count == 2,
        "expected p::PkgArr port binding to lower to 2-element VpiAssignmentPatternOp");
});

RunTest("wave240_hier_struct_param", () =>
{
    const string src = """
        package soc;
          typedef struct packed {
            int XdatSize;
            int Fnum;
          } cfg_t;
        endpackage
        module tile_top #(parameter soc::cfg_t soc_cfg = '0);
          localparam soc::cfg_t cb_cfg = '{XdatSize: 525, Fnum: soc_cfg.Fnum};
        endmodule
        module soc_top #(parameter soc::cfg_t soc_cfg = '0);
          localparam soc::cfg_t cb_cfg = '{XdatSize: 525, Fnum: soc_cfg.Fnum};
          genvar a;
          generate
            for (a = 0; a < 2; a++) begin : gen_tiles
              tile_top #(.soc_cfg(soc_cfg)) tile();
            end
          endgenerate
        endmodule
        module t;
          parameter soc::cfg_t top_cfg = '{XdatSize: 10, Fnum: 4};
          soc_top #(.soc_cfg(top_cfg)) soc_top();
          int x0, x1;
          initial begin
            x0 = soc_top.cb_cfg.XdatSize;
            x1 = soc_top.gen_tiles[0].tile.cb_cfg.XdatSize;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w240_hparam.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w240_hparam");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var assigns = rt.GetFactory(UhdmObjectType.Assignment).ToList();
    var a0 = assigns.First(a => a.GetFieldRef("Lhs")?.Name == "x0").GetFieldRef("Rhs");
    var a1 = assigns.First(a => a.GetFieldRef("Lhs")?.Name == "x1").GetFieldRef("Rhs");
    AssertTrue(a0?.ObjectType == UhdmObjectType.Constant && a0.GetFieldString("VpiValue").Contains("525"),
        "expected soc_top.cb_cfg.XdatSize to fold to 525");
    AssertTrue(a1?.ObjectType == UhdmObjectType.Constant && a1.GetFieldString("VpiValue").Contains("525"),
        "expected soc_top.gen_tiles[0].tile.cb_cfg.XdatSize to fold to 525");
});

RunTest("wave240_pkg_localparam_type", () =>
{
    const string src = """
        package A;
          typedef bit [9:1] word_t;
          localparam type WORD_T = word_t;
        endpackage
        module t;
          import A::WORD_T;
          A::WORD_T x;
          WORD_T y;
          string s;
          initial begin
            s = $typename(A::WORD_T);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w240_pkgtype.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w240_pkgtype");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var rhs = rt.GetFactory(UhdmObjectType.Assignment).First(a => a.GetFieldRef("Lhs")?.Name == "s").GetFieldRef("Rhs");
    AssertTrue(rhs?.ObjectType == UhdmObjectType.Constant && rhs.GetFieldString("VpiValue") == "STRING:bit[9:1]",
        "expected $typename(A::WORD_T) to resolve to bit[9:1]");
});

RunTest("wave240_generate_class", () =>
{
    const string src = """
        module t;
          virtual class ChildAgentBase;
            pure virtual function int id();
          endclass
          ChildAgentBase agents[2];
          for (genvar i = 0; i < 2; i++) begin : gfor
            class ChildAgent extends ChildAgentBase;
              function int id();
                return i;
              endfunction
            endclass
            ChildAgent agent = new();
            initial agents[i] = agent;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w240_gencls.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w240_gencls");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var names = rt.GetFactory(UhdmObjectType.ClassDefn).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
    AssertTrue(names.Contains("t.gfor[0]::ChildAgent") && names.Contains("t.gfor[1]::ChildAgent"),
        "expected distinct generated class definitions t.gfor[0]::ChildAgent and t.gfor[1]::ChildAgent");
});

RunTest("wave241_gen_if_case_loop_defparam", () =>
{
    const string src = """
        module m2(output wire [31:0] o);
          parameter PAR2 = 10;
          assign o = PAR2;
        endmodule
        module m1 #(parameter int W = 0) (output wire [31:0] o);
          generate
            if (W == 0) begin
              m2 u_if(.o(o));
              defparam u_if.PAR2 = 8;
            end
          endgenerate
        endmodule
        module t;
          wire [31:0] o0, o1, o2;
          m1 #(0) u0(.o(o0));
          generate
            case (1)
              1: begin
                m2 u_case(.o(o1));
                defparam u_case.PAR2 = 12;
              end
              default: begin end
            endcase
            for (genvar i = 0; i < 1; i++) begin : gfor
              m2 u_for(.o(o2));
              defparam u_for.PAR2 = 16;
            end
          endgenerate
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w241_gendp.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w241_gendp");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    static string? GetParamVal(UhdmDatabase database, string instName, string paramName)
    {
        var mod = database.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == instName);
        if (mod is null) return null;
        foreach (var pa in mod.GetFieldList("Param_assigns"))
            if (pa.GetFieldRef("Lhs")?.Name == paramName)
                return pa.GetFieldRef("Rhs")?.GetFieldString("VpiValue");
        return null;
    }
    var vIf = GetParamVal(rt, "u_if", "PAR2");
    var vCase = GetParamVal(rt, "u_case", "PAR2");
    var vFor = GetParamVal(rt, "u_for", "PAR2");
    AssertTrue(vIf is not null && vIf.Contains("8"), $"expected u_if.PAR2 == 8, got {vIf}");
    AssertTrue(vCase is not null && vCase.Contains("12"), $"expected u_case.PAR2 == 12, got {vCase}");
    AssertTrue(vFor is not null && vFor.Contains("16"), $"expected u_for.PAR2 == 16, got {vFor}");
});

RunTest("wave241_ansi_net_output_tieout", () =>
{
    const string src = """
        module sub(
          output wire out1 = 1'b1,
          output integer out18 = 32'h18
        );
        endmodule
        module t;
          wire out1;
          integer out18;
          sub u(.out1(out1), .out18(out18));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w241_tieout.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w241_tieout");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var sub = rt.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == "u");
    AssertTrue(sub is not null, "expected sub instance u");
    var ca = sub!.GetFieldList("Instance_items")
        .Concat(rt.GetFactory(UhdmObjectType.ContAssign).Where(c => c.Parent == sub))
        .FirstOrDefault(c => c.ObjectType == UhdmObjectType.ContAssign &&
                             c.GetFieldBool("VpiNetDeclAssign") &&
                             c.GetFieldRef("Lhs")?.Name == "out1");
    AssertTrue(ca is not null, "expected VpiNetDeclAssign ContAssign for ANSI output wire out1");
});

RunTest("wave241_cont_assign_unpacked_concat", () =>
{
    const string src = """
        module t;
          wire [31:0] arr[0:1];
          assign arr[0:1] = {{16'hffff, 16'h0000}, {16'ha0a0, 16'h0000}};
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w241_cunpack.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w241_cunpack");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var ca = rt.GetFactory(UhdmObjectType.ContAssign).FirstOrDefault(c =>
        c.GetFieldRef("Lhs")?.Name == "arr" || c.GetFieldRef("Lhs")?.GetFieldRef("Actual_group")?.Name == "arr");
    var rhs = ca?.GetFieldRef("Rhs");
    AssertTrue(rhs is { ObjectType: UhdmObjectType.Operation } &&
               rhs.GetFieldInt("VpiOpType") == UhdmVpi.VpiConcatOp &&
               rhs.GetFieldList("Operands").Count == 2,
        $"expected VpiConcatOp with 2 operands, got {rhs?.ObjectType}/{rhs?.GetFieldInt("VpiOpType")}/count={rhs?.GetFieldList("Operands").Count}");
});

RunTest("wave241_union_real_member_width", () =>
{
    const string src = """
        module t;
          union {
            bit [7:0] val1;
            real r;
          } u;
          initial u.r = 1.24;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w241_ureal.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w241_ureal");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    // Members of unpacked unions are paths. The reader takes the 64-bit width
    // from the member's real typespec.
    var lhs = rt.GetFactory(UhdmObjectType.Assignment).Single().GetFieldRef("Lhs");
    AssertTrue(lhs is { ObjectType: UhdmObjectType.HierPath, Name: "u.r" }, $"expected HierPath u.r, got {lhs?.ObjectType} {lhs?.Name}");
    var ts = rt.GetFactory(UhdmObjectType.TypespecMember).Single(m => m.Name == "r").GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
    AssertTrue(ts?.ObjectType == UhdmObjectType.RealTypespec, $"expected RealTypespec on member r, got {ts?.ObjectType}");
});

RunTest("wave242_genvar_compound_assignments", () =>
{
    const string src = """
        module t;
          genvar g;
          logic [31:0] a = 0, b = 0, c = 0, d = 0;
          generate
            for (g = 8; g <= 16; g *= 2) begin : gmul
              initial a[g] = 1'b1;
            end
            for (g = 16; g >= 8; g /= 2) begin : gdiv
              initial b[g] = 1'b1;
            end
            for (g = 8; g <= 16; g <<= 1) begin : gshl
              initial c[g] = 1'b1;
            end
            for (g = 16; g >= 8; g >>>= 1) begin : gasr
              initial d[g] = 1'b1;
            end
          endgenerate
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w242_geninc.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w242_geninc");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    static string[] Indices(UhdmDatabase database, string name) =>
        database.GetFactory(UhdmObjectType.GenScopeArray)
            .First(a => a.Name == name)
            .GetFieldList("Gen_scopes")
            .Select(s => s.Name)
            .ToArray();
    AssertTrue(Indices(rt, "gmul").SequenceEqual(["gmul[8]", "gmul[16]"]), "expected gmul[8], gmul[16]");
    AssertTrue(Indices(rt, "gdiv").SequenceEqual(["gdiv[16]", "gdiv[8]"]), "expected gdiv[16], gdiv[8]");
    AssertTrue(Indices(rt, "gshl").SequenceEqual(["gshl[8]", "gshl[16]"]), "expected gshl[8], gshl[16]");
    AssertTrue(Indices(rt, "gasr").SequenceEqual(["gasr[16]", "gasr[8]"]), "expected gasr[16], gasr[8]");
});

RunTest("wave242_type_param_override_packed_dims", () =>
{
    const string src = """
        package p;
          typedef logic [15:0] w16_t;
        endpackage
        module foo #(parameter type bar = logic) (output int sz);
          localparam int B = $bits(bar);
          assign sz = B;
        endmodule
        module t;
          typedef struct packed { logic a; logic b; } s_t;
          int s0, s1, s2;
          foo #(.bar(s_t[7:0])) u0(.sz(s0));
          foo #(.bar(s_t[2:0][5:0])) u1(.sz(s1));
          foo #(.bar(p::w16_t[3:0])) u2(.sz(s2));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w242_typeparam.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w242_typeparam");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    static string? GetParamVal(UhdmDatabase database, string instName, string paramName)
    {
        var mod = database.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == instName);
        if (mod is null) return null;
        foreach (var pa in mod.GetFieldList("Param_assigns"))
            if (pa.GetFieldRef("Lhs")?.Name == paramName)
                return pa.GetFieldRef("Rhs")?.GetFieldString("VpiValue");
        return null;
    }
    var b0 = GetParamVal(rt, "u0", "B");
    var b1 = GetParamVal(rt, "u1", "B");
    var b2 = GetParamVal(rt, "u2", "B");
    AssertTrue(b0 is not null && b0.Contains("16"), $"expected u0.B == 16, got {b0}");
    AssertTrue(b1 is not null && b1.Contains("36"), $"expected u1.B == 36, got {b1}");
    AssertTrue(b2 is not null && b2.Contains("64"), $"expected u2.B == 64, got {b2}");
});

RunTest("wave243_fread_omitted_start_arg", () =>
{
    const string src = """
        module t;
          byte mem[20:10];
          int fd, code;
          initial begin
            code = $fread(mem, fd, , 1);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w243_fread.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w243_fread");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var call = rt.GetFactory(UhdmObjectType.SysFuncCall).FirstOrDefault(c => c.Name == "$fread");
    AssertTrue(call is not null, "expected $fread SysFuncCall");
    var args = call!.GetFieldList("Tf_call_args");
    AssertTrue(args.Count == 4, $"expected 4 $fread args, got {args.Count}");
    AssertTrue(args[2].ObjectType == UhdmObjectType.Operation && args[2].GetFieldInt("VpiOpType") == UhdmVpi.VpiNullOp,
        $"expected arg[2] VpiNullOp, got {args[2].ObjectType}/{args[2].GetFieldInt("VpiOpType")}");
    AssertTrue(args[3].ObjectType == UhdmObjectType.Constant && args[3].GetFieldString("VpiValue").EndsWith(":1"),
        $"expected arg[3] constant 1, got {args[3].ObjectType}/{args[3].GetFieldString("VpiValue")}");
});

RunTest("wave243_unconnected_drive_directives", () =>
{
    const string src = """
        module t;
          wire o0, o1, on, or_;
          wire [3:0] ow;
          wire od;
          sub_0 u0 (.o(o0));
          sub_1 u1 (.o(o1), .ow(ow));
          sub_n un (.o(on));
          sub_r ur (.o(or_));
          sub_d ud (.o(od));
        endmodule
        `unconnected_drive pull0
        module sub_0 (input i, output wire o);
          assign o = i;
        endmodule
        `unconnected_drive pull1
        module sub_1 (input i, input [3:0] iw, output wire o, output wire [3:0] ow);
          assign o = i;
          assign ow = iw;
        endmodule
        module sub_d (input i = 1'b0, output wire o);
          assign o = i;
        endmodule
        `nounconnected_drive
        module sub_n (input i, output wire o);
          assign o = i;
        endmodule
        `unconnected_drive pull1
        `resetall
        module sub_r (input i, output wire o);
          assign o = i;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w243_ud.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w243_ud");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    static UhdmNode? HighConn(UhdmDatabase database, string instName, string portName)
    {
        var mod = database.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == instName);
        if (mod is null) return null;
        var port = mod.Many(UhdmVpi.VpiPort).FirstOrDefault(p => p.Name == portName);
        return port?.One(UhdmVpi.VpiHighConn);
    }
    var h0 = HighConn(rt, "u0", "i");
    var h1 = HighConn(rt, "u1", "i");
    var h1w = HighConn(rt, "u1", "iw");
    var hd = HighConn(rt, "ud", "i");
    var hn = HighConn(rt, "un", "i");
    var hr = HighConn(rt, "ur", "i");
    AssertTrue(h0 is not null && h0.ObjectType == UhdmObjectType.Constant && h0.GetFieldString("VpiValue").EndsWith(":0"),
        $"expected u0.i pull0 constant, got {h0?.ObjectType}/{h0?.GetFieldString("VpiValue")}");
    AssertTrue(h1 is not null && h1.ObjectType == UhdmObjectType.Constant && h1.GetFieldString("VpiValue").EndsWith(":1"),
        $"expected u1.i pull1 constant, got {h1?.ObjectType}/{h1?.GetFieldString("VpiValue")}");
    AssertTrue(h1w is not null && h1w.ObjectType == UhdmObjectType.Constant && h1w.GetFieldInt("VpiSize") == 4 &&
        (h1w.GetFieldString("VpiValue") is "HEX:f" or "BIN:1111" or "UINT:15" or "DEC:15"),
        $"expected u1.iw 4'b1111, got {h1w?.GetFieldInt("VpiSize")}/{h1w?.GetFieldString("VpiValue")}");
    AssertTrue(hd is not null && hd.ObjectType == UhdmObjectType.Constant && hd.GetFieldString("VpiValue").EndsWith(":0"),
        $"expected ud.i explicit default 0 over pull1, got {hd?.ObjectType}/{hd?.GetFieldString("VpiValue")}");
    AssertTrue(hn is null, "expected un.i unconnected after nounconnected_drive");
    AssertTrue(hr is null, "expected ur.i unconnected after resetall");
});

RunTest("wave243_packed_select_index_width_barrier", () =>
{
    const string src = """
        module t (input logic cond, input logic [31:0] cnt, input logic [7:0][30:0] q, output logic [30:0] y);
          assign y = q[cond ? (3'd2 - cnt[2:0]) : 3'd0];
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w243_selbar.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w243_selbar");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var ips = rt.GetFactory(UhdmObjectType.IndexedPartSelect).FirstOrDefault();
    AssertTrue(ips is not null, "expected IndexedPartSelect");
    var baseExpr = ips!.GetFieldRef("Base_expr");
    AssertTrue(baseExpr is not null && baseExpr.ObjectType == UhdmObjectType.Operation && baseExpr.GetFieldInt("VpiOpType") == UhdmVpi.VpiMultOp,
        $"expected Base_expr VpiMultOp, got {baseExpr?.ObjectType}/{baseExpr?.GetFieldInt("VpiOpType")}");
    var ops = baseExpr!.GetFieldList("Operands");
    AssertTrue(ops.Count >= 1 && ops[0].ObjectType == UhdmObjectType.Operation && ops[0].GetFieldInt("VpiOpType") == UhdmVpi.VpiCastOp &&
        ops[0].GetFieldInt("VpiSize") == 0 && ops[0].GetFieldRef("Typespec") is null,
        $"expected self-determined VpiCastOp barrier on index operand, got {ops.FirstOrDefault()?.ObjectType}/{ops.FirstOrDefault()?.GetFieldInt("VpiOpType")}");
});

RunTest("wave243_const_func_multidim_packed_return", () =>
{
    const string src = """
        module t;
          localparam int WIDTH = 32;
          localparam int NUM_RAM_BLOCKS = 2;
          typedef logic [NUM_RAM_BLOCKS:0][31:0] block_index_t;
          function automatic block_index_t index_calc(input int W, input int N);
            index_calc[0] = '0;
            for (int i = 0; i < N; i++)
              index_calc[i + 1] = W / N + {31'h0, (i < (W % N))};
            for (int i = 0; i < N; i++)
              index_calc[i + 1] += index_calc[i];
            return index_calc;
          endfunction
          function automatic block_index_t fill_ones();
            fill_ones[0] = '1;
            fill_ones[1] = '0;
            fill_ones[2] = 32'h5;
            return fill_ones;
          endfunction
          localparam block_index_t RAM_BLOCK_INDEX = index_calc(WIDTH, NUM_RAM_BLOCKS);
          localparam block_index_t ONES_INDEX = fill_ones();
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w243_packedret.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w243_packedret");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    static string? GetParamVal(UhdmDatabase database, string paramName)
    {
        var mod = database.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == "t");
        if (mod is null) return null;
        foreach (var pa in mod.GetFieldList("Param_assigns"))
            if (pa.GetFieldRef("Lhs")?.Name == paramName)
                return pa.GetFieldRef("Rhs")?.GetFieldString("VpiValue");
        return null;
    }
    var ram = GetParamVal(rt, "RAM_BLOCK_INDEX");
    var ones = GetParamVal(rt, "ONES_INDEX");
    AssertTrue(ram is not null && ram.EndsWith("200000001000000000", StringComparison.OrdinalIgnoreCase),
        $"expected RAM_BLOCK_INDEX == 96'h00000020_00000010_00000000, got {ram}");
    AssertTrue(ones is not null && ones.EndsWith("500000000ffffffff", StringComparison.OrdinalIgnoreCase),
        $"expected ONES_INDEX == 96'h00000005_00000000_ffffffff, got {ones}");
});

RunTest("wave244_multidim_packed_indexed_part_select", () =>
{
    const string src = """
        module t (input logic [3:0] idx, output logic [31:0] y, output logic [31:0] z);
          logic [11:0][7:0] d;
          logic [0:11][7:0] a;
          assign y = d[idx+:4];
          assign z = a[idx+:4];
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w244_mdips.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w244_mdips");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var ipsList = rt.GetFactory(UhdmObjectType.IndexedPartSelect).ToList();
    AssertEq(ipsList.Count, 2);
    foreach (var ips in ipsList)
    {
        AssertEq(ips.GetFieldRef("Width_expr")?.GetFieldString("VpiValue"), "UINT:32");
        var be = ips.GetFieldRef("Base_expr");
        AssertTrue(be is not null && be.ObjectType == UhdmObjectType.Operation &&
            (be.GetFieldInt("VpiOpType") == UhdmVpi.VpiMultOp || be.GetFieldInt("VpiOpType") == UhdmVpi.VpiAddOp),
            $"expected scaled Base_expr on multi-dim IndexedPartSelect, got {be?.ObjectType}/{be?.GetFieldInt("VpiOpType")}");
    }
    AssertEq(ipsList[0].GetFieldInt("VpiIndexedPartSelectType"), UhdmVpi.VpiPosIndexed);
    AssertEq(ipsList[1].GetFieldInt("VpiIndexedPartSelectType"), UhdmVpi.VpiNegIndexed);
});

RunTest("wave244_multidim_unpacked_md_index", () =>
{
    const string src = """
        module t (input logic [1:0] i0, input logic [1:0] i1, input logic [2:0] i2, output logic [7:0] y, output logic [7:0] c_oob, output logic [7:0] c_ok);
          reg [7:0] mem[2:0][1:3][5:2];
          assign y = mem[i0][i1][i2];
          assign c_oob = mem[1][0][5];
          assign c_ok = mem[0][1][3];
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w244_mdidx.sv")], new ElaborationOptions { TopModule = "t", FlattenMultidimArrays = true });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w244_mdidx");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.Designs[0].Many(UhdmVpi.UhdmtopModules)[0];
    var cas = top.Many(UhdmVpi.VpiContAssign).ToList();
    var dynIdx = cas[0].GetFieldRef("Rhs")?.GetFieldRef("VpiIndex");
    AssertTrue(dynIdx is not null && dynIdx.ObjectType == UhdmObjectType.Operation &&
        dynIdx.GetFieldString("VpiDecompile") == "vfe.md_index" && dynIdx.GetFieldList("Operands").Count == 3,
        $"expected vfe.md_index with 3 operands, got {dynIdx?.ObjectType}/{dynIdx?.GetFieldString("VpiDecompile")}");
    AssertEq(cas[1].GetFieldRef("Rhs")?.GetFieldRef("VpiIndex")?.GetFieldString("VpiValue"), "UINT:36");
    AssertEq(cas[2].GetFieldRef("Rhs")?.GetFieldRef("VpiIndex")?.GetFieldString("VpiValue"), "UINT:1");
});

RunTest("wave244_gate_array_and_top_udp", () =>
{
    const string srcGates = """
        module t (input logic [3:0] a, input logic [3:0] b, input logic [1:0] e, output logic [7:0] out);
          wire [1:0] d;
          and u0a[3:0] (out[7:4], a[0], b[3:0]);
          bufif1 bufb[1:0] ({d[1], d[0]}, {b[1], b[0]}, {~e[1], ~e[0]});
          assign out[1:0] = d;
        endmodule
        """;
    var resG = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(srcGates, "w244_garr.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(resG.TryGetValue(out var dbG, out var errG), errG?.Message ?? "w244_garr");
    var rtG = UhdmDatabase.Load(dbG!.ToPackedBytes());
    var gates = rtG.GetFactory(UhdmObjectType.Gate).ToList();
    AssertEq(gates.Count, 6);
    var bufs = gates.Where(g => g.GetFieldString("VpiDefName") == "bufif1").ToList();
    AssertEq(bufs.Count, 2);
    foreach (var bf in bufs)
    {
        var outTerm = bf.GetFieldList("Prim_terms")[0].GetFieldRef("Expr");
        AssertEq(outTerm?.ObjectType, UhdmObjectType.BitSelect);
    }

    const string srcUdp = """
        primitive p(output id_2, input id_1);
          table
            1 : 0;
            0 : 1;
          endtable
        endprimitive
        """;
    var resU = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(srcUdp, "w244_topudp.sv")], new ElaborationOptions());
    AssertTrue(resU.TryGetValue(out var dbU, out var errU), errU?.Message ?? "w244_topudp");
    var rtU = UhdmDatabase.Load(dbU!.ToPackedBytes());
    AssertEq(rtU.Designs[0].Many(UhdmVpi.UhdmtopModules).Count, 1);
    AssertEq(rtU.GetFactory(UhdmObjectType.Udp).Count, 1);
});

RunTest("wave244_ranged_localparam_real_rounding", () =>
{
    const string src = """
        module t;
          localparam [7:0] P1 = 123.45;
          localparam P4 = 123.45;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w244_realparam.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w244_realparam");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).First(m => m.Name == "t");
    string? p1 = null, p4 = null;
    foreach (var pa in top.GetFieldList("Param_assigns"))
    {
        var nm = pa.GetFieldRef("Lhs")?.Name;
        var val = pa.GetFieldRef("Rhs")?.GetFieldString("VpiValue");
        if (nm == "P1") p1 = val;
        if (nm == "P4") p4 = val;
    }
    AssertTrue(p1 is not null && !p1.StartsWith("REAL:", StringComparison.Ordinal) && p1 == "HEX:7b",
        $"expected ranged P1 rounded integral 123 (hex 7b), got {p1}");
    AssertTrue(p4 is not null && p4.StartsWith("REAL:", StringComparison.Ordinal),
        $"expected untyped P4 to remain REAL, got {p4}");
});

RunTest("wave244_time_array_fixed_initializer", () =>
{
    const string src = """
        module t;
          time pEdgeTime[3] = '{-1, -1, -1};
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w244_timearr.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w244_timearr");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var arr = rt.GetFactory(UhdmObjectType.ArrayVar).FirstOrDefault(a => a.Name == "pEdgeTime");
    var expr = arr?.GetFieldRef("Expr");
    AssertTrue(expr is not null && expr.ObjectType == UhdmObjectType.Operation &&
        expr.GetFieldInt("VpiOpType") == UhdmVpi.VpiAssignmentPatternOp &&
        expr.GetFieldList("Operands").Count == 3,
        $"expected 3-operand VpiAssignmentPatternOp initializer on pEdgeTime, got {expr?.ObjectType}");
});

RunTest("wave245_real_cast_preserves_signed_and_wide", () =>
{
    const string src = """
        module t;
          real r1, r2;
          initial begin
            r1 = real'(4'sb1111);
            r2 = real'(96'hf0000000_00000000_00000000);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w245_realcast.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w245_realcast");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var casts = rt.GetFactory(UhdmObjectType.Operation)
        .Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiCastOp)
        .ToList();
    AssertTrue(casts.Count >= 2, $"expected at least 2 un-folded real VpiCastOp nodes, got {casts.Count}");
});

RunTest("wave245_dynamic_dim_array_query", () =>
{
    const string src = """
        module t;
          logic [5:2][7:2][9:2] arr;
          integer dim;
          integer q;
          initial q = $left(arr, dim);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w245_dynquery.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w245_dynquery");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var conds = rt.GetFactory(UhdmObjectType.Operation)
        .Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiConditionOp)
        .ToList();
    AssertTrue(conds.Count >= 3, $"expected nested VpiConditionOp chain for 3D dynamic $left query, got {conds.Count}");
});

RunTest("wave245_packed_typedef_level_signedness", () =>
{
    const string src = """
        module t;
          typedef logic signed [2:0] named_t;
          typedef named_t [1:0] named_named_t;
          typedef logic signed [1:0][2:0] named_unnamed_t;
          named_named_t [1:0] nn;
          named_unnamed_t [1:0] nu;
          logic [3:0] a, b, c, d;
          initial begin
            a = $signed((nn[1] >>> 1) >> 5);
            b = $signed((nn[1][1] >>> 1) >> 2);
            c = $signed((nu[1] >>> 1) >> 5);
            d = $signed((nu[1][1] >>> 1) >> 2);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w245_packsign.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w245_packsign");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var signedPs = rt.GetFactory(UhdmObjectType.PartSelect)
        // UHDM part-selects have no VpiSigned field; the typespec carries the sign.
        .Where(ps => ps.GetFieldBool("VpiStructMember") &&
            ps.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldBool("VpiSigned") == true)
        .ToList();
    AssertEq(signedPs.Count, 2);
});

RunTest("wave246_sva_forward_event_clocking", () =>
{
    const string src = """
        module t (input clk);
          bit toggle = 0;
          int inc2 = 0;
          assert property (@(e) not toggle) inc2++;
          event e;
          always @(posedge clk) ->e;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w246_evclk.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w246_evclk");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var asrt = rt.GetFactory(UhdmObjectType.AssertStmt).Single();
    var pspec = asrt.GetFieldRef("VpiProperty");
    var ev = pspec?.One(UhdmVpi.VpiClockingEvent);
    var cond = ev?.One(UhdmVpi.VpiCondition);
    AssertTrue(cond is { ObjectType: UhdmObjectType.RefObj }, "expected RefObj clocking condition for @(e)");
    AssertTrue(cond!.GetFieldRef("Actual_group") is { ObjectType: UhdmObjectType.NamedEvent }, "expected forward event e to resolve to NamedEvent");
});

RunTest("wave246_sva_named_property_disable_merge", () =>
{
    const string src = """
        module t (input clk);
          int cyc = 0;
          logic out = 1;
          property check_if_gt_5(signed [31:0] c);
            @(posedge clk) disable iff (c <= 1) c > 5;
          endproperty
          property check_var(var int m);
            check_if_gt_5(m + 1);
          endproperty
          assert property (disable iff (cyc < 5) check_var(cyc));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w246_propnamed.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w246_propnamed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var asrt = rt.GetFactory(UhdmObjectType.AssertStmt).Single();
    var outer = asrt.GetFieldRef("VpiProperty");
    AssertTrue(outer?.One(UhdmVpi.VpiDisableCondition) is not null, "expected outer disable iff condition");
    var inner = outer?.One(UhdmVpi.VpiPropertyExpr);
    AssertTrue(inner is { ObjectType: UhdmObjectType.PropertySpec }, "expected nested PropertySpec from inlined property with disable iff");
    AssertTrue(inner?.One(UhdmVpi.VpiClockingEvent) is not null, "expected inner clocking event on inlined PropertySpec");
});

RunTest("wave247_package_struct_param_member_access", () =>
{
    const string src = """
        package pkg;
          typedef struct packed {
            logic [3:0] msk;
            logic [3:0] dat;
          } STR_t;
        endpackage
        package csr_pkg;
          typedef pkg::STR_t reg_t;
          localparam reg_t REG_RST = 8'h34;
        endpackage
        module t (output logic [3:0] out);
          assign out = csr_pkg::REG_RST.msk;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w247_pkgdot.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w247_pkgdot");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(rt.GetFactory(UhdmObjectType.HierPath).Count(), 0);
    var rhs = rt.GetFactory(UhdmObjectType.ContAssign).Single().GetFieldRef("Rhs");
    AssertTrue(rhs is { ObjectType: UhdmObjectType.Constant }, $"expected folded Constant RHS, got {rhs?.ObjectType}");
    AssertEq(rhs!.GetFieldInt("VpiSize"), 4L);
    AssertEq(rhs.GetFieldString("VpiValue"), "HEX:3");
});

RunTest("wave247_tristate_inout_pullup_net_types", () =>
{
    const string src = """
        module sub (inout tri1 a, inout tri0 b);
          pullup(a);
          pulldown(b);
        endmodule
        module t (inout wire wa, inout wire wb);
          sub u (.a(wa), .b(wb));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w247_tri.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w247_tri");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var nets = rt.GetFactory(UhdmObjectType.LogicNet).ToList();
    AssertTrue(nets.Any(n => n.GetFieldInt("VpiNetType") == UhdmVpi.VpiTri1), "expected VpiTri1 net");
    AssertTrue(nets.Any(n => n.GetFieldInt("VpiNetType") == UhdmVpi.VpiTri0), "expected VpiTri0 net");
    var gates = rt.GetFactory(UhdmObjectType.Gate).Select(g => g.GetFieldString("VpiDefName")).ToList();
    AssertTrue(gates.Any(g => g.EndsWith("pullup", StringComparison.OrdinalIgnoreCase)), "expected pullup gate");
    AssertTrue(gates.Any(g => g.EndsWith("pulldown", StringComparison.OrdinalIgnoreCase)), "expected pulldown gate");
});

RunTest("wave248_sva_nested_abort_and_nonconsec", () =>
{
    const string src = """
        module t (input logic clk, input logic r, input logic a, input logic b, input logic d);
          assert property (@(posedge clk) reject_on (r) accept_on (a) b);
          assert property (@(posedge clk) a[=2] |-> d);
          cover property (@(posedge clk) (a ##[1:$] b) and (d ##1 b));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w248_sva.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w248_sva");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(rt.GetFactory(UhdmObjectType.AssertStmt).Count(), 2);
    AssertEq(rt.GetFactory(UhdmObjectType.Cover).Count(), 1);
    var ops = rt.GetFactory(UhdmObjectType.Operation).Select(o => (int)o.GetFieldInt("VpiOpType")).ToList();
    AssertTrue(ops.Contains(UhdmVpi.VpiRejectOnOp), "expected VpiRejectOnOp");
    AssertTrue(ops.Contains(UhdmVpi.VpiAcceptOnOp), "expected VpiAcceptOnOp");
    AssertTrue(ops.Contains(UhdmVpi.VpiNonConsecRepeatOp), "expected VpiNonConsecRepeatOp");
});

RunTest("wave248_sva_gclk_future_sysfuncs", () =>
{
    const string src = """
        module t (input logic clk, input logic a);
          global clocking @(posedge clk);
          endclocking
          assert property (@(posedge clk) $future_gclk(a) == a);
          assert property (@(posedge clk) $rising_gclk(a) || $falling_gclk(a) || $steady_gclk(a) || $changing_gclk(a));
          assert property (@(posedge clk) $past_gclk(a) || $rose_gclk(a) || $fell_gclk(a) || $stable_gclk(a) || $changed_gclk(a));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w248_gclk.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w248_gclk");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var calls = rt.GetFactory(UhdmObjectType.SysFuncCall).Select(c => c.GetFieldString("VpiName")).ToHashSet(StringComparer.Ordinal);
    foreach (var fn in new[] { "$future_gclk", "$rising_gclk", "$falling_gclk", "$steady_gclk", "$changing_gclk",
                               "$past_gclk", "$rose_gclk", "$fell_gclk", "$stable_gclk", "$changed_gclk" })
        AssertTrue(calls.Contains(fn), $"expected SysFuncCall {fn}");
});

RunTest("wave249_sva_property_local_vars", () =>
{
    const string src = """
        module t (input logic clk, input logic valid, input int cyc);
          property p_nonoverlap;
            int prev;
            @(posedge clk) (valid, prev = cyc) |=> (cyc == prev + 1);
          endproperty
          assert property (p_nonoverlap);

          property p_track(int sig);
            int prev;
            @(posedge clk) (1, prev = sig) |=> (sig == prev + 1);
          endproperty
          assert property (p_track(cyc));

          property p_init_local;
            int x = 0;
            @(posedge clk) valid ##1 (cyc > x);
          endproperty
          cover property (p_init_local);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w249_sva_lv.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w249_sva_lv");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(rt.GetFactory(UhdmObjectType.AssertStmt).Count(), 2);
    AssertEq(rt.GetFactory(UhdmObjectType.Cover).Count(), 1);
    var pdeclsWithVars = rt.GetFactory(UhdmObjectType.PropertyDecl)
        .Where(p => p.GetFieldList("Variables").Count > 0)
        .ToList();
    AssertTrue(pdeclsWithVars.Count >= 2, $"expected PropertyDecl with Variables, got {pdeclsWithVars.Count}");
    var matchOps = rt.GetFactory(UhdmObjectType.Operation)
        .Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiListOp &&
                    o.GetFieldList("Attributes").Any(a => a.GetFieldString("VpiName") == "vfe.sva.match_item"))
        .ToList();
    AssertTrue(matchOps.Count >= 2, $"expected vfe.sva.match_item ops, got {matchOps.Count}");
});

RunTest("wave249_checker_program_method_calls", () =>
{
    const string src = """
        checker CHK();
          function void f();
            $printtimescale;
          endfunction
        endchecker
        program PRG;
          function void f();
            $printtimescale;
          endfunction
        endprogram
        module t;
          CHK chk();
          PRG prg();
          initial begin
            chk.f();
            prg.f();
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w249_chk_prg.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w249_chk_prg");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var mods = rt.GetFactory(UhdmObjectType.ModuleInst).Select(m => m.GetFieldString("VpiName")).ToHashSet(StringComparer.Ordinal);
    AssertTrue(mods.Contains("chk") && mods.Contains("prg"), "expected chk and prg ModuleInsts");
});

RunTest("wave249_immediate_assert_and_named_begin_scope", () =>
{
    const string src = """
        module t;
          initial begin : outer_blk
            assert (1 == 1);
            $display("%m");
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w249_blk.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w249_blk");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(rt.GetFactory(UhdmObjectType.NamedBegin).Count(), 1);
    AssertEq(rt.GetFactory(UhdmObjectType.ImmediateAssert).Count(), 1);
});

RunTest("wave250_force_release_unpacked_and_wide_slices", () =>
{
    const string src = """
        module t (input logic clk);
          logic [95:0] wide_bus;
          logic [3:0] arr[2];
          real rarr[2];
          always @(posedge clk) begin
            force wide_bus[95:1] = 95'h12345;
            release wide_bus[95:1];
            force arr[1][2:1] = 2'b10;
            release arr[1];
            force rarr[0] = 1.5;
            release rarr[0];
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w250_force.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w250_force");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(rt.GetFactory(UhdmObjectType.Force).Count(), 3);
    AssertEq(rt.GetFactory(UhdmObjectType.Release).Count(), 3);
});

RunTest("wave250_force_release_unpacked_struct_and_partial_live", () =>
{
    const string src = """
        typedef struct packed { logic sig1; logic sig2; } ps_t;
        typedef struct { int x; int arr[4]; ps_t pt; } us_t;
        module t (input logic clk, input logic a, input logic b);
          ps_t s1inst;
          us_t my_struct;
          initial force s1inst.sig1 = a;
          always @(posedge clk) begin
            force s1inst.sig1 = b;
            force my_struct.x = 0;
            force my_struct.arr[2] = 2;
            force my_struct.pt.sig2 = 1'b1;
            release my_struct.x;
            release my_struct.arr[2];
            release my_struct.pt.sig2;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w250_struct_force.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w250_struct_force");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(rt.GetFactory(UhdmObjectType.Force).Count(), 5);
    AssertEq(rt.GetFactory(UhdmObjectType.Release).Count(), 3);
});

RunTest("wave251_function_fork_join_none_and_initial_local_delay", () =>
{
    const string src = """
        module t;
          function int fun(int val);
            fork
              $display("abc");
            join_none
            return val + 2;
          endfunction
          initial begin
            byte q[$];
            q.push_back(8'h12);
            #0;
            $display("%0d %0d", fun(2), q.size());
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w251_coro.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w251_coro");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ForkStmt).Any(f => f.GetFieldInt("VpiJoinType") == UhdmVpi.VpiJoinNone),
               "expected VpiJoinNone fork in function");
    AssertEq(rt.GetFactory(UhdmObjectType.DelayControl).Count(), 1);
});

RunTest("wave251_initial_vif_edge_and_output_arg", () =>
{
    const string src = """
        interface Bus;
          bit data;
        endinterface
        module t;
          Bus intf();
          virtual Bus vif = intf;
          bit ok = 0;
          function logic write_data(output bit data);
            data = ~data;
            return data;
          endfunction
          initial @(posedge vif.data) ok = 1;
          initial begin
            #1;
            if (!write_data(vif.data)) $stop;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w251_vif.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w251_vif");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(rt.GetFactory(UhdmObjectType.EventControl).Count(), 1);
});

RunTest("wave252_risefall_and_dynamic_realtime_delays", () =>
{
    const string src = """
        module t;
          logic in = 0;
          wire out_assign, out_buf;
          wire #(5,3.3) out_net;
          realtime d = 2.0;
          wire out_dyn;
          assign #(5,3) out_assign = in;
          buf #(5,3) u_buf (out_buf, in);
          assign out_net = in;
          assign #d out_dyn = ~in;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w252_dly.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w252_dly");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var dcs = rt.GetFactory(UhdmObjectType.DelayControl).ToList();
    AssertTrue(dcs.Any(d => d.GetFieldRef("Delay") is { ObjectType: UhdmObjectType.Operation } op &&
                            op.GetFieldInt("VpiOpType") == UhdmVpi.VpiListOp &&
                            op.GetFieldList("Operands").Count == 2),
               "expected Delay3 list op for #(5,3)");
    AssertTrue(dcs.Any(d => d.GetFieldString("VpiDelay") == "#d" && d.GetFieldRef("Delay") is not null),
               "expected dynamic realtime delay expression");
});

RunTest("wave252_array_bitsel_inertial_and_mixed_sensitivity", () =>
{
    const string src = """
        module t;
          logic clk = 0;
          logic [3:0] data = 0;
          logic [3:0] val [3];
          logic [3:0] out_q;
          assign #4 val[1] = val[0];
          always @(posedge clk or data) out_q <= data;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w252_mix.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w252_mix");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(rt.GetFactory(UhdmObjectType.DelayControl).Count(), 1);
    AssertEq(rt.GetFactory(UhdmObjectType.EventControl).Count(), 1);
});

RunTest("wave253_drive_strength_gates_and_cont_assigns", () =>
{
    const string src = """
        module t (input logic clk1, input logic clk2);
          wire [1:0] bus;
          pullup u_pu0 (bus[0]);
          buf (strong0, pull1) u_buf0 (bus[0], clk1);
          not (strong0, pull1) u_not1 (bus[1], clk2);
          wire a;
          assign (supply0, supply1) a = 1'b0;
          assign (pull0, pull1) a = 1'b1;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w253_str.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w253_str");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var gates = rt.GetFactory(UhdmObjectType.Gate).ToList();
    AssertTrue(gates.Any(g => g.GetFieldInt("VpiStrength0") == 64 && g.GetFieldInt("VpiStrength1") == 32),
               "expected (strong0, pull1) on buf/not gate");
    AssertTrue(gates.Any(g => g.GetFieldInt("VpiStrength0") == 1 && g.GetFieldInt("VpiStrength1") == 32),
               "expected (highz0, pull1) default on pullup");
    var cas = rt.GetFactory(UhdmObjectType.ContAssign).ToList();
    AssertTrue(cas.Any(c => c.GetFieldInt("VpiStrength0") == 128 && c.GetFieldInt("VpiStrength1") == 128),
               "expected (supply0, supply1) on ContAssign");
});

RunTest("wave253_net_decl_drive_strengths", () =>
{
    const string src = """
        module t;
          wire (weak0, weak1) a = 1'b0;
          assign (pull0, pull1) a = 1'b1;
          wire (pull1, strong0) b = 1'b1;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w253_ndstr.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w253_ndstr");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var cas = rt.GetFactory(UhdmObjectType.ContAssign).ToList();
    AssertTrue(cas.Any(c => c.GetFieldInt("VpiStrength0") == 8 && c.GetFieldInt("VpiStrength1") == 8),
               "expected (weak0, weak1) copied onto net-decl ContAssign");
    AssertTrue(cas.Any(c => c.GetFieldInt("VpiStrength0") == 64 && c.GetFieldInt("VpiStrength1") == 32),
               "expected reversed (pull1, strong0) mapped to s0=64, s1=32");
});

RunTest("wave254_inout_struct_and_interface_tristate_ports", () =>
{
    const string src = """
        typedef struct { bit x; } u_struct_t;
        typedef struct packed { bit x; } p_struct_t;
        interface ifc;
          wire [7:0] data;
        endinterface
        module u_mh (inout u_struct_t u_i, inout u_struct_t u_o);
          assign u_o.x = u_i.x;
        endmodule
        module p_mh (inout p_struct_t p_i, inout p_struct_t p_o);
          assign p_o.x = p_i.x;
        endmodule
        module dut (inout wire [7:0] data, input bit oe, input logic [7:0] val);
          assign data = oe ? val : 8'hzz;
        endmodule
        module t;
          u_struct_t u_i, u_o;
          p_struct_t p_i, p_o;
          ifc ifc0();
          bit oe;
          logic [7:0] val;
          u_mh u1 (u_i, u_o);
          p_mh p1 (p_i, p_o);
          dut d1 (.data(ifc0.data), .oe(oe), .val(val));
          assign ifc0.data = 8'hzz;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w254_tri.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w254_tri");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.Port).Count(p => p.GetFieldInt("VpiDirection") == UhdmVpi.VpiInout) >= 5,
               "expected inout struct and interface net ports");
});

RunTest("wave254_always_comb_task_call_deps", () =>
{
    const string src = """
        module t (input logic sel, output logic val);
          logic l0;
          task do_inner();
            l0 = 1'b1;
          endtask
          task do_outer();
            do_inner();
          endtask
          always_comb begin
            l0 = 1'b0;
            if (sel) do_outer();
          end
          assign val = l0;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w254_comb.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w254_comb");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(rt.GetFactory(UhdmObjectType.TaskCall).Count(), 2);
});

RunTest("wave255_const_func_unpacked_array_and_sformatf_p", () =>
{
    const string src = """
        module t;
          function integer get_element;
            input integer index;
            input integer array_arg[0:3];
            get_element = array_arg[index];
          endfunction
          localparam integer arr[0:3] = '{10, 11, 12, 13};
          localparam integer elem2 = get_element(2, arr);
          parameter int Q[$] = '{1, 2};
          parameter int D[] = '{3, 4};
          parameter int A[int] = '{1: 10, 2: 20};
          typedef struct { int f, s; } s_t;
          parameter s_t S = '{f: 10, s: 20};
          parameter string QS = $sformatf(">%p<", Q);
          parameter string DS = $sformatf(">%p<", D);
          parameter string AS = $sformatf(">%p<", A);
          parameter string SS = $sformatf(">%p<", S);
          initial if (elem2 == 12 && QS == ">'{1, 2}<" && DS == ">'{3, 4}<" && AS == ">'{1:10, 2:20}<" && SS == ">'{f:10, s:20}<") $display("ok");
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w255_avec.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w255_avec");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    // String parameters have no node. Each of the four text comparisons
    // folds, leaving a constant 1 in the condition when the text is right.
    var constants = rt.GetFactory(UhdmObjectType.Constant).ToList();
    var line = constants.Single(c => c.GetFieldString("VpiValue") == "STRING:ok").LineNo;
    var checks = constants.Where(c => c.LineNo == line).Select(c => c.GetFieldString("VpiValue")).Where(v => v is "UINT:0" or "UINT:1");
    AssertEq(string.Join(",", checks), "UINT:1,UINT:1,UINT:1,UINT:1");
});

RunTest("wave255_class_only_unit_and_double_colon_collision", () =>
{
    const string src = """
        class setup_coefficients;
          static function int create();
            return 1;
          endfunction
        endclass
        class biquad_vseq;
          int c_setup = setup_coefficients::create();
          function void setup_coefficients();
          endfunction
        endclass
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w255_col.sv")], new ElaborationOptions());
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w255_col");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var design = rt.GetFactory(UhdmObjectType.Design).First();
    AssertEq(design.GetFieldList("TopModules").Count(), 1);
    AssertEq(design.GetFieldList("AllClasses").Count(), 2);
});

RunTest("wave255_func_local_params_and_unit_array_port", () =>
{
    const string src = """
        parameter int HwDataAttr[1] = '{1};
        module sub (input int region_attrs_i[1], output logic [3:0] o);
          function automatic [3:0] orer(input [3:0] in);
            parameter MASK_W = 2;
            localparam [MASK_W-1:0] MASK = '1;
            return in | MASK;
          endfunction
          always_comb o = orer(4'b1000);
        endmodule
        module t;
          logic [3:0] y;
          sub u_hw_sel (.region_attrs_i(HwDataAttr), .o(y));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w255_fparam.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w255_fparam");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.Port).Any(p => p.Name == "region_attrs_i" && p.GetFieldRef("High_conn") != null), "HwDataAttr port conn");
});

RunTest("wave255_nested_named_genblk_hier", () =>
{
    const string src = """
        module One;
          logic one = 1'b1;
        endmodule
        module t (input logic clk);
          generate
            begin : namedif2
              if (1'b1)
                One ifcell2();
            end
          endgenerate
          generate
            begin : genfor
              for (genvar i = 0; i < 2; i = i + 1)
                One cellfor20();
            end
          endgenerate
          always @(posedge clk) begin
            if (namedif2.genblk1.ifcell2.one !== 1'b1) $stop;
            if (genfor.genblk1[0].cellfor20.one !== 1'b1) $stop;
            if (genfor.genblk1[1].cellfor20.one !== 1'b1) $stop;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w255_gen.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w255_gen");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.GenScope).Any(g => g.Name == "namedif2"), "namedif2 GenScope");
    AssertTrue(rt.GetFactory(UhdmObjectType.GenScope).Any(g => g.Name == "genfor"), "genfor GenScope");
});

RunTest("wave255_hier_struct_param_through_gen_loop", () =>
{
    const string src = """
        package cfg_pkg;
          typedef struct packed { int Width; int Depth; } cfg_t;
        endpackage
        module tile #(parameter cfg_pkg::cfg_t c = '{Width: 8, Depth: 4});
          localparam cfg_pkg::cfg_t cb_cfg = c;
        endmodule
        module soc;
          for (genvar i = 0; i < 2; i++) begin : gen_tiles
            tile #(.c('{Width: 16, Depth: 8})) t_i();
          end
        endmodule
        module t;
          soc soc_top();
          initial begin
            if (soc_top.gen_tiles[0].t_i.cb_cfg.Width != 16) $stop;
            if (soc_top.gen_tiles[1].t_i.cb_cfg.Depth != 8) $stop;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w255_hier.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w255_hier");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.Parameter).Any(p => p.Name == "cb_cfg"), "cb_cfg param");
});

RunTest("wave256_mda_subarray_and_cond_ternary", () =>
{
    const string src = """
        typedef int arr1_t[3];
        typedef int arr2_t[2][3];
        class Cls;
          int cnt;
          function arr1_t get_arr(int d);
            arr1_t r = (d > 1) ? get_arr(d - 1) : '{d, d * 2, d * 3};
            cnt++;
            return r;
          endfunction
          function arr2_t get_arr2(int d);
            arr2_t r = (d > 1) ? get_arr2(d - 1) : '{2{'{d, d * 2, d * 3}}};
            cnt++;
            return r;
          endfunction
        endclass
        module t (input logic clk, input logic en, input logic a[1], output logic b[1]);
          logic [31:0] A[8][1];
          logic [31:0] row[1];
          always_ff @(posedge clk) begin
            b <= en ? a : b;
            row <= A[0];
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w256_mda.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w256_mda");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ArrayVar).Count() >= 4, "expected MDA/ternary ArrayVars");
});

RunTest("wave256_fixed_array_of_class_queues", () =>
{
    const string src = """
        class txn;
          int cid;
        endclass
        typedef txn txn_q_t[$];
        module t (input logic clk);
          txn_q_t qs[2];
          txn cur[2];
          always_ff @(posedge clk) begin
            if (qs[0].size() > 0) cur[0] = qs[0].pop_front();
            else qs[0].push_back(cur[0]);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w256_qcls.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w256_qcls");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ArrayVar).Any(a => a.Name == "qs"), "qs ArrayVar");
});

RunTest("wave256_struct_2d_array_pattern_and_ref_queue", () =>
{
    const string src = """
        module t;
          typedef struct { int a; int b4[4]; } sab4u_t;
          typedef struct packed { int a; bit [3:0][31:0] b4; } sab4p_t;
          typedef integer q_t[$];
          sab4u_t ab4u[2][3];
          sab4p_t ab4p[2][3];
          function void q_set(ref q_t q);
            q.push_back(42);
          endfunction
          function q_t q_ret();
            return '{101};
          endfunction
          initial begin
            q_t iq;
            ab4p = '{2{'{3{'{10, '{2{20, 30}}}}}}};
            ab4u = '{2{'{3{'{10, '{2{20, 30}}}}}}};
            q_set(iq);
            iq = q_ret();
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w256_spat.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w256_spat");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ArrayVar).Any(a => a.Name == "ab4u"), "ab4u ArrayVar");
    AssertTrue(rt.GetFactory(UhdmObjectType.ArrayVar).Any(a => a.Name == "ab4p"), "ab4p ArrayVar");
});

RunTest("wave256_dyn_mixed_record_arg_and_member_foreach", () =>
{
    const string src = """
        module t;
          typedef struct { string path; int offset; int size; } slice_t;
          class ral_reg;
            function void add_hdl_path(slice_t slices[]);
              foreach (slices[i]) $display("%s", slices[i].path);
            endfunction
          endclass
          class Cls;
            ral_reg m_counters[4];
            function new();
              foreach (this.m_counters[i]) this.m_counters[i] = new;
            endfunction
            function void build();
              foreach (this.m_counters[i])
                this.m_counters[i].add_hdl_path('{'{$sformatf("C[%0d]", i), -1, -1}});
            endfunction
          endclass
          initial begin
            Cls c = new;
            c.build();
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w256_cast.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w256_cast");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ClassDefn).Count() >= 2, "expected ral_reg and Cls");
});

RunTest("wave257_typename_pkg_typeparam_and_inherited_param_types", () =>
{
    const string src = """
        package A;
          typedef bit [9:1] word_t;
          localparam type WORD_T = word_t;
        endpackage
        class ParamClass #(string P = "ABC", R = "GDF");
        endclass
        module t #(parameter int X = 0, Y = 1);
          parameter bit G = 1'b0, H = 1'b1;
          typedef struct packed { struct packed { logic a; } b; } f_t;
          f_t s1;
          initial begin
            automatic ParamClass pc = new;
            if ($typename(A::WORD_T) != "bit[9:1]") $stop;
            if ($typename(Y) != "int") $stop;
            if ($typename(H) != "bit") $stop;
            if ($typename(pc.R) != "string") $stop;
            if ($typename(s1.b.a) != "logic") $stop;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w257_tn.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w257_tn");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ModuleInst).Any(), "expected elaborated module t");
});

RunTest("wave257_covergroup_stub_and_tracing_off_attr", () =>
{
    const string src = """
        module t (input logic clk);
          /* verilator tracing_off */
          reg [7:0] cyc = 8'd0;
          covergroup counter1 @(posedge clk);
            cp: coverpoint cyc;
          endgroup
          counter1 c1 = new();
          always @(posedge clk) begin
            cyc <= cyc + 1;
            c1.sample();
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w257_cg.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w257_cg");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ClassDefn).Any(c => c.Name.EndsWith("counter1", StringComparison.Ordinal)), "counter1 stub class");
    var cycVar = rt.GetFactory(UhdmObjectType.LogicVar).FirstOrDefault(v => v.Name == "cyc");
    AssertTrue(cycVar != null && cycVar.GetFieldList("Attributes").Any(a => a.Name == "vfe.tracing_off.1"), "expected vfe.tracing_off.1 on cyc");
});

RunTest("wave257_timing_dynscope_and_unpacked_slice_cmp", () =>
{
    const string src = """
        static int counts[10];
        class Foo;
          static task do_something();
            for (int i = 0; i < 4; i++) begin
              int ci = i;
              fork begin
                counts[ci] = i;
              end join_none
              ci++;
            end
          endtask
        endclass
        module t;
          bit a[5:0];
          bit b[5:0];
          initial begin
            int desired[10];
            counts = '{10{0}};
            desired = '{10{1}};
            a = '{1, 1, 1, 0, 0, 0};
            b = '{0, 0, 0, 1, 1, 1};
            if (!(a[5:3] == b[2:0])) $stop;
            if (counts != desired) Foo::do_something();
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w257_dyn.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w257_dyn");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ArrayVar).Count() >= 4, "expected unpacked arrays");
});

RunTest("wave258_net_port_tri0_tri1_nettype", () =>
{
    const string src = """
        module t_up (inout tri1 z);
        endmodule
        module t_down (inout tri0 z);
        endmodule
        module t_na (z);
          inout tri1 z;
        endmodule
        interface ifc_tri(inout tri1 p);
          wire w;
        endinterface
        module t;
          tri z0, z1, zn;
          t_down u0(.z(z0));
          t_up u1(.z(z1));
          t_na u2(.z(zn));
          ifc_tri u_i(.p(z1));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w258_tri.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w258_tri");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var nets = rt.GetFactory(UhdmObjectType.LogicNet).ToList();
    AssertTrue(nets.Any(n => n.Name == "z" && n.GetFieldInt("VpiNetType") == UhdmVpi.VpiTri1), "expected VpiTri1 on ANSI inout tri1 port");
    AssertTrue(nets.Any(n => n.Name == "z" && n.GetFieldInt("VpiNetType") == UhdmVpi.VpiTri0), "expected VpiTri0 on ANSI inout tri0 port");
    AssertTrue(nets.Any(n => n.Name == "p" && n.GetFieldInt("VpiNetType") == UhdmVpi.VpiTri1), "expected VpiTri1 on interface header port");
});

RunTest("wave258_interface_plain_wire_tristate_driver", () =>
{
    const string src = """
        interface ifc;
          wire [1:0] w;
          logic en;
          logic [1:0] wint;
          assign w = en ? wint : 2'bzz;
        endinterface
        module drv(ifc io, input logic [1:0] din);
          assign io.w = din;
        endmodule
        module t;
          ifc u_a();
          logic [1:0] va;
          assign u_a.w = va;
          drv u_d(.io(u_a), .din(2'b11));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w258_if.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w258_if");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ContAssign).Count() >= 3, "expected internal and external ContAssign drivers");
});

RunTest("wave259_modport_clocking_port", () =>
{
    const string src = """
        interface axi_if;
          logic clk;
          wire rlast;
          wire rvalid;
          clocking cb @(posedge clk);
            inout rlast, rvalid;
          endclocking
          modport md1(clocking cb, inout clk, rlast, rvalid);
          modport md2(clocking cb);
        endinterface
        module sub(axi_if.md1 axi1, axi_if.md2 axi2);
          initial begin
            axi1.cb.rvalid <= 1'b1;
            axi2.cb.rlast <= 1'b1;
          end
        endmodule
        module t;
          axi_if axi_vi();
          sub i_sub(.axi1(axi_vi), .axi2(axi_vi));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w259_cb.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w259_cb");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var ports = rt.GetFactory(UhdmObjectType.Port).ToList();
    AssertTrue(ports.Any(p => p.Name == "axi1" && p.GetFieldInt("VpiDirection") == UhdmVpi.VpiRef), "expected VpiRef scope port axi1");
    AssertTrue(ports.Any(p => p.Name == "axi2" && p.GetFieldInt("VpiDirection") == UhdmVpi.VpiRef), "expected VpiRef scope port axi2");
});

RunTest("wave259_iface_packed_struct_array", () =>
{
    const string src = """
        interface types_if #(parameter int N = 4);
          typedef struct packed {
            logic en;
            logic [3:0] tag;
          } meta_t;
          typedef struct packed {
            meta_t meta;
            logic [N-1:0] data;
          } pkt_t;
        endinterface
        module wrapper;
          types_if #(8) types();
          typedef types.pkt_t pkt_t;
          pkt_t [1:0] out_pkt;
        endmodule
        module t;
          wrapper u_wrapper();
          logic [3:0] tag0;
          initial tag0 = u_wrapper.out_pkt[0].meta.tag;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w259_pkt.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w259_pkt");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.HierPath).Any(), "expected HierPath for u_wrapper.out_pkt[0].meta.tag");
});

RunTest("wave260_setuphold_delayed_ports", () =>
{
    const string src = """
        module t(input clk, input d, input t_in);
          wire delayed_CLK, delayed_D;
          reg notifier;
          logic [3:0] sh1 = 1, sh2;
          wire [5:0] BL_X2;
          wire [3:0] BL_1 = 4'b1100;
          specify
            $setuphold(posedge clk, negedge d, 0, 0, notifier, (0:0:0), 0, delayed_CLK, delayed_D);
            $setuphold(posedge sh1, negedge d, 0, 0, notifier, , , sh2);
            $setuphold(posedge clk &&& sh1, BL_1, 0, 0, , , , delayed_CLK, BL_X2[4:1]);
            $setuphold(posedge clk, negedge d, 0, 0, notifier, (0:0:0), 0, t_in);
          endspecify
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w260_sh.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w260_sh");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var cas = rt.GetFactory(UhdmObjectType.ContAssign).ToList();
    AssertTrue(cas.Count >= 4, $"expected >=4 passthrough ContAssigns, got {cas.Count}");
    AssertTrue(!cas.Any(c => c.One(UhdmVpi.VpiLhs)?.Name == "t_in"), "must not drive VpiInput port t_in");
});

RunTest("wave260_verilator_timing_off_on", () =>
{
    const string src = """
        module t;
          event e1, e2;
          initial begin
            int x;
            // verilator timing_off
            #1 fork
              @e1;
              @e2;
            join
            @e1 wait (x == 4) x = #1 8;
            // verilator timing_on
            @e1;
          end
          initial #2 ->e1;
          // verilator timing_off
          initial #2 ->e2;
          // verilator timing_on
          initial #3 $stop;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w260_toff.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w260_toff");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ForkStmt).Count() == 0, "fork under timing_off must lower as Begin");
    AssertTrue(rt.GetFactory(UhdmObjectType.WaitStmt).Count() == 0, "wait under timing_off must be dropped");
    AssertTrue(rt.GetFactory(UhdmObjectType.DelayControl).Count() == 2, "only #2->e1 and #3 $stop delays should remain");
});

RunTest("wave261_synopsys_case_pragmas", () =>
{
    const string src = """
        module t(input logic a, input logic b);
          always @* begin
            case ({a, b}) // synopsys full_case
              2'b00: ;
              2'b01: ;
              2'b10: ;
            endcase
            case (1'b1) // synopsys full_case parallel_case
              a: ;
              b: ;
            endcase
            case (1'b1) // synopsys parallel_case
              a: ;
              b: ;
            endcase
            case (1'b1) // synopsys parallel_full
              a: ;
            endcase
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w261_synth.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w261_synth");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var cases = rt.GetFactory(UhdmObjectType.CaseStmt).ToList();
    AssertTrue(cases.Count == 4, $"expected 4 CaseStmt, got {cases.Count}");
    bool HasAttr(UhdmNode n, string nm) => n.Many(UhdmVpi.VpiAttribute).Any(a => a.Name == nm);
    AssertTrue(HasAttr(cases[0], "vfe.synth_full_case.1") && !HasAttr(cases[0], "vfe.synth_parallel_case.1"), "case 0 full_case only");
    AssertTrue(HasAttr(cases[1], "vfe.synth_full_case.1") && HasAttr(cases[1], "vfe.synth_parallel_case.1"), "case 1 full_case+parallel_case");
    AssertTrue(!HasAttr(cases[2], "vfe.synth_full_case.1") && HasAttr(cases[2], "vfe.synth_parallel_case.1"), "case 2 parallel_case only");
    AssertTrue(!HasAttr(cases[3], "vfe.synth_full_case.1") && !HasAttr(cases[3], "vfe.synth_parallel_case.1"), "case 3 parallel_full must not match");
});

RunTest("case_checks_from_config_file_and_before_directive", () =>
{
    const string src = """
        module t(input a);
          initial begin
            case (a)
              1'b0: ;
            endcase
            case (a) // synopsys full_case
              `undef SOME_MACRO
              1'b0: ;
            endcase
          end
        endmodule
        """;
    var directives = new List<CaseDirective>();
    AssertTrue(VerilatorConfig.Parse("""
        `verilator_config
        // Only the first case is on these lines.
        parallel_case -file "*/cfg?.sv" -lines 2-4
        full_case -file "other.sv"
        split_var -module "t" -var "a"
        """, directives, []) is null, "directives accepted");
    AssertEq(directives.Count, 2);
    AssertTrue(directives[0].Covers(@"C:\src\cfg1.sv", 3) && !directives[0].Covers("src/cfg1.sv", 5), "path and line match");
    foreach (var bad in (string[])["full_case -file \"a.sv\"", "`verilator_config\nlint_off -rule WIDTH", "`verilator_config\nfull_case"])
        AssertTrue(VerilatorConfig.Parse(bad, [], []) is not null, bad);

    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "src/cfg1.sv")], new ElaborationOptions { TopModule = "t", CaseDirectives = directives });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "cfg1");
    var cases = UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.CaseStmt).ToList();
    bool Has(int i, string name) => cases[i].Many(UhdmVpi.VpiAttribute).Any(a => a.Name == name);
    AssertTrue(Has(0, "vfe.synth_parallel_case.1") && !Has(0, "vfe.synth_full_case.1"), "case 0 from the file");
    AssertTrue(Has(1, "vfe.synth_full_case.1") && !Has(1, "vfe.synth_parallel_case.1"), "case 1 from its pragma");
});

RunTest("computed_cycle_delay_bounds_are_folded", () =>
{
    const string src = """
        module t(input clk, a, b);
          localparam N = 2;
          assert property (@(posedge clk) a ##(1+2) b);
          assert property (@(posedge clk) a ##[1:N+1] b);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "bounds.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "bounds");
    var values = UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Range)
        .Select(r => (r.GetFieldRef("Left_expr")?.GetFieldString("VpiValue"), r.GetFieldRef("Right_expr")?.GetFieldString("VpiValue"))).ToList();
    AssertTrue(values.Any(v => v.Item1?.EndsWith(":3") == true && v.Item2 == v.Item1), $"##(1+2) in {string.Join(" ", values)}");
    AssertTrue(values.Any(v => v.Item1?.EndsWith(":1") == true && v.Item2?.EndsWith(":3") == true), $"##[1:N+1] in {string.Join(" ", values)}");
});

RunTest("wave262_static_class_array_return", () =>
{
    const string src = """
        class string_utils;
          typedef string array_of_string[];
          static function array_of_string split_by_dash(string s);
            string parts[$];
            parts.push_back(s);
            return parts;
          endfunction
        endclass
        class filter;
          local function new();
            string parts[] = string_utils::split_by_dash("*");
          endfunction
        endclass
        module t;
          const filter f = new();
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w262_cls_arr.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w262_cls_arr");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var fn = rt.GetFactory(UhdmObjectType.Function).FirstOrDefault(f => f.Name == "split_by_dash");
    AssertTrue(fn is not null, "expected split_by_dash Function");
    var retTs = fn!.GetFieldRef("Return")?.GetFieldRef("Typespec");
    if (retTs?.ObjectType == UhdmObjectType.RefTypespec) retTs = retTs.GetFieldRef("Actual_typespec");
    AssertTrue(retTs?.ObjectType == UhdmObjectType.ArrayTypespec && retTs.GetFieldInt("VpiArrayType") == UhdmVpi.VpiDynamicArray,
        "split_by_dash must return dynamic ArrayTypespec");
    var partsVar = rt.GetFactory(UhdmObjectType.ArrayVar).FirstOrDefault(v => v.Name == "parts" && v.GetFieldInt("VpiArrayType") == UhdmVpi.VpiDynamicArray);
    AssertTrue(partsVar?.GetFieldRef("Expr") is not null, "local dynamic array parts must retain initializer call Expr");
});

RunTest("wave262_nested_stream_cast", () =>
{
    const string src = """
        typedef bit bit_q_t[$];
        module t;
          byte unsigned p[$];
          bit bits[$];
          initial begin
            p = {8'h84, 8'haa};
            bits = {<<8{bit_q_t'({<<{p}})}};
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w262_stream.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w262_stream");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var cast = rt.GetFactory(UhdmObjectType.Operation).FirstOrDefault(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiCastOp);
    AssertTrue(cast is not null, "expected VpiCastOp for bit_q_t'(...)");
    var cts = cast!.GetFieldRef("Typespec");
    if (cts?.ObjectType == UhdmObjectType.RefTypespec) cts = cts.GetFieldRef("Actual_typespec");
    AssertTrue(cts?.ObjectType == UhdmObjectType.ArrayTypespec && cts.GetFieldInt("VpiArrayType") == UhdmVpi.VpiQueueArray,
        "bit_q_t cast must carry VpiQueueArray ArrayTypespec");
});

RunTest("wave263_config_work_liblist", () =>
{
    const string srcTop = """
        module t;
          m1 u_1();
          m2 u_2();
        endmodule
        config cfg1;
          design t;
          default liblist liba libb;
        endconfig
        """;
    const string srcA = """
        module m1; m3 u_13(); endmodule
        module m3; endmodule
        """;
    const string srcB = """
        module m2; m3 u_23(); endmodule
        module m3; endmodule
        """;
    var res = UhdmElaborator.ElaborateResult(
        [SyntaxTree.FromText(srcTop, "top.sv"), SyntaxTree.FromText(srcA, "liba.sv"), SyntaxTree.FromText(srcB, "libb.sv")],
        new ElaborationOptions
        {
            TopModule = "cfg1",
            SourceLibraries = new Dictionary<string, string> { ["liba.sv"] = "liba", ["libb.sv"] = "libb" },
        });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w263_cfg");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var u1 = rt.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == "u_1");
    var u2 = rt.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == "u_2");
    var u23 = rt.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == "u_23");
    AssertTrue(u1?.GetFieldString("VpiLibrary") == "liba" && u1.GetFieldString("VpiDefName") == "liba@m1", "u_1 from liba");
    AssertTrue(u2?.GetFieldString("VpiLibrary") == "libb" && u2.GetFieldString("VpiDefName") == "libb@m2", "u_2 from libb");
    AssertTrue(u23?.GetFieldString("VpiLibrary") == "liba" && u23.GetFieldString("VpiDefName") == "liba@m3", "u_23 follows default liblist liba");
});

RunTest("wave263_config_libmap", () =>
{
    var tmpDir = Path.Combine(Path.GetTempPath(), "vfe_w263_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tmpDir);
    try
    {
        var fA = Path.Combine(tmpDir, "cell_a.sv");
        var fT = Path.Combine(tmpDir, "top.sv");
        var fMap = Path.Combine(tmpDir, "lib.map");
        File.WriteAllText(fA, "module sub; endmodule\n");
        File.WriteAllText(fT, "module t; sub u(); endmodule\n");
        File.WriteAllText(fMap, "// comment\nlibrary mylib cell_*.sv;\n");
        var smA = new SourceManager(); smA.TryReadSource(fA).TryGetValue(out var bufA, out _);
        var smT = new SourceManager(); smT.TryReadSource(fT).TryGetValue(out var bufT, out _);
        var res = UhdmElaborator.ElaborateResult(
            [SyntaxTree.FromBuffer(bufT, smT), SyntaxTree.FromBuffer(bufA, smA)],
            new ElaborationOptions { TopModule = "t", LibMapFiles = [fMap] });
        AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w263_libmap");
        var rt = UhdmDatabase.Load(db!.ToPackedBytes());
        var u = rt.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == "u");
        AssertTrue(u?.GetFieldString("VpiLibrary") == "mylib" && u.GetFieldString("VpiDefName") == "mylib@sub", "libmap assigns mylib");
    }
    finally
    {
        Directory.Delete(tmpDir, true);
    }
});

RunTest("wave264_gate_array_widths", () =>
{
    const string src = """
        module t(input logic [7:0] a, input logic [7:0] b, output logic [7:0] y);
          and u[7:0] (y[7:0], a[7:0], b[7:0]);
          logic [3:0] arr[2];
          logic [3:0] o[2];
          or u2[1:0] (o[0], arr[0], {4{a[0]}});
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w264_gate.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w264_gate");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.Gate).Count() >= 8, "expected expanded gate array instances");
});

RunTest("wave264_genblk_ieee27_6", () =>
{
    const string src = """
        module sub(); endmodule
        module t;
          generate
            begin : direct_ignored
              sub show1();
              if (1) begin
                sub show2();
              end
            end
            begin : if_direct
              if (0) sub unused();
              else if (1) sub chosen();
              if (1) begin
                sub after();
              end
            end
          endgenerate
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w264_genblk.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w264_genblk");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var show2 = rt.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == "show2");
    var chosen = rt.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == "chosen");
    var after = rt.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == "after");
    AssertTrue(show2?.GetFieldString("VpiFullName")?.Contains(".direct_ignored.genblk1.show2") == true, $"unexpected show2 path: {show2?.GetFieldString("VpiFullName")}");
    AssertTrue(chosen?.GetFieldString("VpiFullName")?.Contains(".if_direct.genblk1.chosen") == true, $"unexpected chosen path: {chosen?.GetFieldString("VpiFullName")}");
    AssertTrue(after?.GetFieldString("VpiFullName")?.Contains(".if_direct.genblk2.after") == true, $"unexpected after path: {after?.GetFieldString("VpiFullName")}");
});

RunTest("wave264_default_disable_iff_generate_iface", () =>
{
    const string src = """
        interface if_scope(input bit clk, input bit rst);
          default disable iff (rst);
          assert property (@(posedge clk) 1'b1);
        endinterface
        module t(input bit clk);
          bit rst_mod;
          assert property (@(posedge clk) 1'b1);
          generate
            default disable iff (rst_mod);
          endgenerate
          if_scope u_if(.clk(clk), .rst(rst_mod));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w264_dd.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w264_dd");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var asserts = rt.GetFactory(UhdmObjectType.AssertStmt).ToList();
    AssertTrue(asserts.Count >= 2, $"expected >= 2 AssertStmt, got {asserts.Count}");
    AssertTrue(asserts.All(a => a.GetFieldRef("VpiProperty")?.GetFieldRef("VpiDisableCondition") is not null),
        "all assertions must inherit hoisted default disable iff");
});

RunTest("wave265_chandle_and_dpi_import_export", () =>
{
    const string src = """
        package p;
          import "DPI-C" pure function int pkg_add(input int a, input int b);
        endpackage
        module t;
          import p::*;
          chandle h = null;
          import "DPI-C" context c_imp = function void sv_imp(input chandle p, output int y);
          export "DPI-C" c_exp = function sv_exp;
          function int sv_exp(input int x);
            return pkg_add(x, 1);
          endfunction
          initial begin
            int v;
            sv_imp(h, v);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w265_dpi.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w265_dpi");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var funcs = rt.GetFactory(UhdmObjectType.Function).ToList();
    var pkgAdd = funcs.FirstOrDefault(f => f.Name == "pkg_add");
    AssertTrue(pkgAdd is not null && pkgAdd.GetFieldBool("VpiDPIPure") && pkgAdd.GetFieldString("VpiDPICIdentifier") == "pkg_add", "pkg_add pure DPI import");
    var svImp = funcs.FirstOrDefault(f => f.Name == "sv_imp");
    AssertTrue(svImp is not null && svImp.GetFieldBool("VpiDPIContext") && svImp.GetFieldString("VpiDPICIdentifier") == "c_imp", "sv_imp context DPI import");
    AssertTrue(svImp!.GetFieldList("Attributes").Any(a => a.Name == "vfe.void_return.1"), "sv_imp void return attr");
    var svExp = funcs.FirstOrDefault(f => f.Name == "sv_exp");
    AssertTrue(svExp is not null && svExp.GetFieldString("VpiDPICIdentifier") == "c_exp" &&
        svExp.GetFieldList("Attributes").Any(a => a.Name == "vfe.dpi_export.1"), "sv_exp DPI export");
    AssertTrue(rt.GetFactory(UhdmObjectType.ChandleVar).Any(v => v.Name == "h"), "chandle var emitted");
});

RunTest("wave265_dpi_export_unpack", () =>
{
    const string src = """
        export "DPI-C" task readHEX;
        task readHEX;
          input string file;
          output logic [7:0] stimuli[4];
        endtask
        module tb;
          logic [7:0] res[4];
          initial readHEX("dummy", res);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w265_exp.sv")], new ElaborationOptions { TopModule = "tb" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w265_exp");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var task = rt.GetFactory(UhdmObjectType.Task).FirstOrDefault(t => t.Name == "readHEX");
    AssertTrue(task is not null && task.GetFieldString("VpiDPICIdentifier") == "readHEX" &&
        task.GetFieldList("Attributes").Any(a => a.Name == "vfe.dpi_export.1"), "deferred $unit DPI export task");
});

RunTest("wave266_dpi_scopes_and_open_arrays", () =>
{
    const string src = """
        interface my_if;
          import "DPI-C" function int if_imp(input int a);
        endinterface
        module t;
          typedef struct { int a; int b; } s_t;
          my_if u_if();
          generate
            if (1) begin : g_dpi
              import "DPI-C" function void gen_open(input int d1[], input int d2[][], input s_t s);
            end
          endgenerate
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w266_dpi.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "w266_dpi");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var funcs = rt.GetFactory(UhdmObjectType.Function).ToList();
    AssertTrue(funcs.Any(f => f.Name == "if_imp" && f.GetFieldList("Attributes").Any(a => a.Name == "vfe.dpi_import.1")), "interface DPI import");
    var genOpen = funcs.FirstOrDefault(f => f.Name == "gen_open");
    AssertTrue(genOpen is not null, "generate DPI import");
    var ios = genOpen!.GetFieldList("Io_decls").ToList();
    AssertTrue(ios.Count == 3, $"expected 3 formals, got {ios.Count}");
    // Formals cannot carry attributes in a saved graph, so the function names each open one with its rank.
    var open = genOpen!.GetFieldList("Attributes").Where(a => a.Name == "vfe.dpi_open_array.1")
        .Select(a => a.GetFieldString("VpiValue")).ToList();
    AssertTrue(open.SequenceEqual(["d1:1", "d2:2"]), $"open array formals: {string.Join(' ', open)}");
});

RunTest("wave267_replication_limit", () =>
{
    const string srcOk = """
        module t;
          logic [7:0] x = {8{1'b1}};
        endmodule
        """;
    var okRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(srcOk, "w267_ok.sv")],
        new ElaborationOptions { TopModule = "t", ReplicationLimit = 8 });
    AssertTrue(okRes.IsOk, "replication at limit must pass");
    const string srcBad = """
        module t;
          logic [15:0] x = {16{1'b1}};
        endmodule
        """;
    var badRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(srcBad, "w267_bad.sv")],
        new ElaborationOptions { TopModule = "t", ReplicationLimit = 8 });
    AssertTrue(badRes.TryGetError(out var err) && err.Message.Contains("VFE_REPLICATION_LIMIT"),
        $"expected VFE_REPLICATION_LIMIT error, got {badRes}");
    var zeroRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(srcBad, "w267_zero.sv")],
        new ElaborationOptions { TopModule = "t", ReplicationLimit = 0 });
    AssertTrue(zeroRes.IsOk, "ReplicationLimit = 0 must disable the limit");
});

RunTest("wave268_lint_flag_cli_acceptance", () =>
{
    var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    var dll = Path.Combine(dir, "src", "Vfe.Cli", "bin", "Release", "net11.0", "vfe-cs.dll");
    if (!File.Exists(dll))
        dll = Path.Combine(dir, "src", "Vfe.Cli", "bin", "Debug", "net11.0", "vfe-cs.dll");
    AssertTrue(File.Exists(dll), $"expected vfe-cs.dll at {dll}");
    var tmp = Path.Combine(Path.GetTempPath(), $"vfe_w268_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var sv = Path.Combine(tmp, "t.sv");
        File.WriteAllText(sv, "module t; logic x; endmodule\n");
        var outUhdm = Path.Combine(tmp, "t.uhdm");
        static int RunCli(string dllPath, params string[] cliArgs)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add(dllPath);
            foreach (var a in cliArgs) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.WaitForExit();
            return p.ExitCode;
        }
        // A writer-thread sink loses the thread-local line ending when a log is open.
        var log = Path.Combine(tmp, "errors.jsonl");
        var start = new ProcessStartInfo("dotnet") { RedirectStandardError = true };
        start.ArgumentList.Add(dll);
        start.ArgumentList.Add("--cst-json-mode=bad-mode");
        start.Environment["VELOSIM_LOG"] = log;
        using (var process = Process.Start(start)!)
        {
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            const string message = "error: unknown --cst-json-mode 'bad-mode'";
            AssertTrue(process.ExitCode != 0 && error == message + Environment.NewLine, $"unexpected stderr [{error}]");
            using var record = JsonDocument.Parse(File.ReadLines(log).Single());
            AssertTrue(record.RootElement.GetProperty("message").GetString() == message, "expected the diagnostic without its newline");
        }
        AssertTrue(RunCli(dll, "--no-skip-identical", "-Wall", "-Wno-WIDTH", "--uhdm", outUhdm, sv) == 0,
            "-Wall and -Wno-WIDTH must be accepted");
        AssertTrue(RunCli(dll, "--no-skip-identical", "-Wno-fatal", "--uhdm", outUhdm, sv) != 0,
            "-Wno-fatal must be rejected");
        AssertTrue(RunCli(dll, "--no-skip-identical", "-Wno-CONSTRAINTIGN", "--uhdm", outUhdm, sv) != 0,
            "-Wno-CONSTRAINTIGN must be rejected");
    }
    finally
    {
        Directory.Delete(tmp, true);
    }
});

RunTest("wave269_unpacked_array_cmp_and_const_slice", () =>
{
    const string src = """
        module t;
          typedef struct packed { logic [7:0] a; logic [7:0] b; } pair_t;
          int arr4[4];
          int q[$];
          pair_t p1;
          pair_t parr[2];
          parameter int sliceddn[4:-3] = '{1, 2, 3, 4, 5, 6, 7, 8};
          int twodn[1:0];
          logic ok;
          initial begin
            ok = (arr4 == '{4{10}}) && (q == '{2{1, 2}}) &&
                 (p1 == '{8'hAA, 8'h55}) && (p1 == pair_t'{a: 8'hAA, b: 8'h55}) &&
                 (pair_t'{8'h01, 8'h02} == pair_t'{a: 8'h01, b: 8'h02}) &&
                 (parr == '{'{a: 8'h01, b: 8'h02}, '{8'h03, 8'h04}});
            twodn = sliceddn[3:2];
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w269.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave269 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var ops = rt.GetFactory(UhdmObjectType.Operation).ToList();
    bool foundMulti = ops.Any(n => n.GetFieldInt("VpiOpType") == UhdmVpi.VpiMultiConcatOp);
    bool foundPat = ops.Any(n => n.GetFieldInt("VpiOpType") == UhdmVpi.VpiAssignmentPatternOp &&
        n.GetFieldList("Operands").Count == 2);
    AssertTrue(foundMulti, "expected VpiMultiConcatOp for replicated pattern comparison");
    AssertTrue(foundPat, "expected 2-element VpiAssignmentPatternOp for const slice");
});

RunTest("wave270_vif_unused_subiface_bind", () =>
{
    const string src = """
        interface inner_if;
          logic data;
        endinterface
        interface outer_if;
          inner_if a ();
        endinterface
        class drv;
          virtual outer_if vif;
        endclass
        interface b_if;
          int x = 1;
        endinterface
        module m #(parameter int P = 1)();
        endmodule
        module t;
          bind m b_if if_bind ();
          m #(.P(2)) m_i ();
          drv d;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w270.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave270 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var design = rt.GetFactory(UhdmObjectType.Design).Single();
    var allIfs = design.GetFieldList("AllInterfaces").ToList();
    AssertTrue(allIfs.Any(i => i.Name == "outer_if" &&
        i.GetFieldList("Attributes").Any(a => a.Name == "vfe.vif_proto.1")),
        "expected vfe.vif_proto.1 on uninstantiated outer_if prototype");
    AssertTrue(allIfs.Any(i => i.Name == "inner_if"),
        "expected nested sub-interface inner_if prototype in AllInterfaces");
    var outer = allIfs.First(i => i.Name == "outer_if");
    // InterfaceInst has no Modules relation, and elaborated interface instances
    // are ModuleInst nodes marked as interfaces.
    AssertTrue(outer.GetFieldList("Interfaces").Any(m => m.Name == "a"),
        "expected sub-interface instance 'a' inside outer_if prototype");
    var mi = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "m_i");
    AssertTrue(mi.GetFieldList("Modules").Any(i => i.Name == "if_bind" &&
        i.GetFieldList("Attributes").Any(a => a.Name == "vfe.interface_inst.1")),
        "expected bound interface instance if_bind inside parameterized module m");
});

RunTest("wave271_typename_and_plusargs", () =>
{
    const string src = """
        package A;
          enum { A, B, C = 99 } X;
          typedef bit [9:1] word_t;
          localparam type WORD_T = word_t;
        endpackage
        module t;
          int q3[$:3];
          int q[$];
          string assoc[longint];
          string s1, s2, s3, s4, s5;
          initial begin
            s1 = $typename(q3);
            s2 = $typename(q);
            s3 = $typename(assoc);
            s4 = $typename(A::WORD_T);
            s5 = $typename(A::X);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w271.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave271 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var strings = rt.GetFactory(UhdmObjectType.Constant)
        .Select(c => c.GetFieldString("VpiValue"))
        .Where(v => v.StartsWith("STRING:", StringComparison.Ordinal))
        .Select(v => v["STRING:".Length..])
        .ToHashSet(StringComparer.Ordinal);
    AssertTrue(strings.Contains("int$[$:3]"), $"expected int$[$:3], got: {string.Join(", ", strings)}");
    AssertTrue(strings.Contains("int$[$]"), "expected int$[$]");
    AssertTrue(strings.Contains("string$[longint]"), "expected string$[longint]");
    AssertTrue(strings.Contains("bit[9:1]"), "expected bit[9:1]");
    AssertTrue(strings.Any(s => s.StartsWith("enum{", StringComparison.Ordinal) && s.Contains("A::<unspecified>", StringComparison.Ordinal)),
        $"expected package enum A::<unspecified>, got: {string.Join(", ", strings)}");
});

RunTest("wave272_union_real_and_mixed_struct_returns", () =>
{
    const string src = """
        class Cls;
        endclass
        module t;
          typedef struct { int b[$]; } st_t;
          typedef struct { string a; string b; } pair_t;
          typedef struct { Cls obj; int n; } obj_st_t;
          union { bit [7:0] val1; real r; } u;
          function automatic st_t make_st();
            return st_t'{b: '{1, 2}};
          endfunction
          function automatic pair_t make_pair(string x, string y);
            return '{x, y};
          endfunction
          function automatic obj_st_t make_obj();
            Cls c = new;
            return '{c, 43};
          endfunction
          st_t s;
          pair_t p;
          obj_st_t o;
          initial begin
            u.r = 1.25;
            s = make_st();
            s = st_t'{'{3, 4}};
            p = make_pair("a", "b");
            o = make_obj();
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w272.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave272 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.UnionTypespec).Any(u => u.GetFieldList("Members").Any(m => m.Name == "r")),
        "expected unpacked union member r");
    AssertTrue(rt.GetFactory(UhdmObjectType.Operation)
        .Any(op => op.GetFieldInt("VpiOpType") == UhdmVpi.VpiAssignmentPatternOp),
        "expected VpiAssignmentPatternOp wrapper for single-member queue struct pattern");
});

RunTest("wave273_class_typedefs_collision_unit_and_gen_class", () =>
{
    const string src = """
        interface class Icls;
          typedef int int_t;
          pure virtual function int ifunc(int_t val);
        endclass
        interface class IclsExt extends Icls;
          pure virtual function int ifuncExt(int_t v1, int_t v2);
        endclass
        class IclsImp implements Icls;
          function int ifunc(Icls::int_t val);
            return val + 1;
          endfunction
        endclass
        virtual class C #(parameter type T = logic, parameter SIZE = 1);
          typedef logic [SIZE-1:0] t_vector;
          typedef T t_array[SIZE-1:0];
          typedef struct {
            t_vector m0[2*SIZE-1:0];
            t_array m1;
          } t_struct;
        endclass
        module t;
          IclsImp i1;
          C #(bit, 4)::t_struct s0;
          initial begin
            i1 = new;
            if (i1.ifunc(2) != 3) $stop;
            if ($size(s0.m0) != 8) $stop;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w273.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave273 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ClassDefn).Any(c => c.Name == "IclsExt"),
        "expected IclsExt ClassDefn");
    AssertTrue(rt.GetFactory(UhdmObjectType.StructTypespec).Any(s => s.GetFieldList("Members").Any(m => m.Name == "m0")),
        "expected parameterized class t_struct member m0");
});

RunTest("wave274_streaming_unpacked_arrays_and_structs", () =>
{
    const string src = """
        module t;
          typedef struct { byte a; logic [3:0] b; } inner_t;
          typedef struct { inner_t inner; byte c; } outer_t;
          typedef bit bit_q_t[$];
          class Holder;
            inner_t s;
          endclass
          outer_t o;
          Holder h;
          logic [31:0] w;
          bit_q_t q;
          initial begin
            h = new;
            w = {>>{o.inner}};
            w = {>>{h.s}};
            q = {>>{bit_q_t'(4'he)}};
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w274.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave274 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var streams = rt.GetFactory(UhdmObjectType.Operation)
        .Where(op => op.GetFieldInt("VpiOpType") == UhdmVpi.VpiStreamLROp)
        .ToList();
    AssertTrue(streams.Count >= 3, $"expected >= 3 VpiStreamLROp nodes, got {streams.Count}");
    AssertTrue(streams.All(op => op.GetFieldList("Attributes").Any(a => a.Name == "vfe.stream_unpacked.1")),
        "expected vfe.stream_unpacked.1 on unpacked struct member and bit_q_t cast streams");
});

RunTest("wave275_block_arrayvar_ref_and_multidim_return", () =>
{
    const string src = """
        interface test_if #(parameter integer FOO = 1);
          logic data;
          localparam integer BAR = FOO + 1;
          modport mp(output data);
        endinterface
        module sub #(parameter int WIDTH = 4) (
            input logic clk,
            ref int vr,
            ref int va[2],
            test_if.mp intf_array[1:0]
        );
          function automatic [WIDTH-1:0] orer(input [WIDTH-1:0] in);
            parameter MASK_W = WIDTH - 2;
            localparam [MASK_W-1:0] MASK = '1;
            return in | MASK;
          endfunction
          function automatic [WIDTH-1:0] orer2(input [WIDTH-1:0] in);
            parameter MASK_W = WIDTH - 3;
            localparam [MASK_W-1:0] MASK = '1;
            return in | MASK;
          endfunction
          always @(posedge clk) begin
            vr <= 32'h987;
            va[0] <= intf_array[0].FOO + intf_array[0].BAR;
            va[1] <= int'(orer(4'b1000)) + int'(orer2(4'b1000));
          end
        endmodule
        module t(input logic clk);
          typedef int arr_t[1:0][3:0];
          test_if #(.FOO(7)) array_interface[1:0] ();
          int vr;
          int va[2];
          int q[$];
          logic [7:0] aa, bb, s8;
          logic s1;
          int i;
          function arr_t valarr();
            return '{'{1,2,3,4}, '{5,6,7,8}};
          endfunction
          function logic [15:0] valf0ed();
            return 16'hf0ed;
          endfunction
          task fun_array(ref int af[2], const ref int cf[2]);
            af[0] = cf[0];
            af[1] = cf[1];
          endtask
          sub #(.WIDTH(4)) u_sub(.clk(clk), .vr(vr), .va(va), .intf_array(array_interface));
          initial begin : blk
            int ca[2];
            int ra[2];
            ca[0] = 32'h1234;
            ca[1] = 32'h2345;
            fun_array(ra, ca);
            aa = 8'haa;
            bb = 8'hbb;
            s1 = {aa, bb}[8];
            s8 = valf0ed()[4+:8];
            q.push_front(32'h10ef);
            s8 = q.sum()[11-:8];
            i = valarr()[1][2];
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w275.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave275 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var valarrFn = rt.GetFactory(UhdmObjectType.Function).FirstOrDefault(f => f.Name == "valarr");
    AssertTrue(valarrFn is not null, "expected valarr Function");
    var retTs = valarrFn!.GetFieldRef("Return")?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
    AssertTrue(retTs?.ObjectType == UhdmObjectType.ArrayTypespec && retTs.GetFieldList("Ranges").Count == 2,
        "expected 2D static ArrayTypespec return for valarr");
    var ports = rt.GetFactory(UhdmObjectType.Port).ToList();
    AssertTrue(ports.Any(p => p.Name == "vr" && p.GetFieldInt("VpiDirection") == UhdmVpi.VpiRef),
        "expected VpiRef module port vr");
    AssertTrue(ports.Any(p => p.Name == "va" && p.GetFieldInt("VpiDirection") == UhdmVpi.VpiRef),
        "expected VpiRef module port va");
    AssertTrue(rt.GetFactory(UhdmObjectType.NamedBegin).Any(b => b.Name == "blk"),
        "expected NamedBegin blk");
});

RunTest("wave276_sva_inferred_disable_inside_case_and_checker", () =>
{
    const string src = """
        checker mutex(input logic [31:0] sig, input bit clk, output bit failure);
          logic [31:0] last_sig;
          assert property (@(negedge clk) $onehot0(sig))
            failure = 1'b0; else failure = 1'b1;
          always_ff @(posedge clk) last_sig <= sig;
        endchecker
        module sub_nodis(output logic d);
          initial d = $inferred_disable;
        endmodule
        module t(input logic clk);
          integer cyc = 0;
          bit failure;
          logic sub_d;
          logic [31:0] addr = 32'h380;
          logic hit;
          default disable iff (cyc[0]);
          mutex check_bus(cyc, clk, failure);
          sub_nodis u_sub(.d(sub_d));
          a1: assert property (@(posedge clk) disable iff ($inferred_disable) (cyc < 4 || cyc > 9));
          always_comb begin
            hit = 0;
            unique case (addr[11:0]) inside
              [12'h380 : 12'h388]: hit = 1;
            endcase
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w276.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave276 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var chk = rt.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == "check_bus");
    AssertTrue(chk is not null, "expected checker ModuleInst check_bus");
    var cports = chk!.GetFieldList("Ports").ToList();
    AssertTrue(cports.Count == 3, $"expected 3 checker ports, got {cports.Count}");
    AssertTrue(cports.All(p => p.GetFieldRef("Low_conn") is not null && p.GetFieldRef("High_conn") is not null),
        "expected all checker ports wired with Low_conn and High_conn");
    var subInst = rt.GetFactory(UhdmObjectType.ModuleInst).FirstOrDefault(m => m.Name == "u_sub");
    AssertTrue(subInst is not null, "expected sub_nodis instance");
    bool foundZeroConst = rt.GetFactory(UhdmObjectType.Assignment)
        .Any(a => a.GetFieldRef("Lhs")?.Name == "d" &&
                  a.GetFieldRef("Rhs")?.ObjectType == UhdmObjectType.Constant &&
                  a.GetFieldRef("Rhs")?.GetFieldInt("VpiSize") == 1);
    AssertTrue(foundZeroConst, "expected $inferred_disable without default disable iff to lower to 1-bit zero Constant");
});

RunTest("wave277_const_fn_return_and_packed_sysfunct", () =>
{
    const string src = """
        module t(input logic clk);
          localparam int WIDTH = 32;
          localparam int NUM_RAM_BLOCKS = 2;
          typedef logic [NUM_RAM_BLOCKS:0][31:0] block_index_t;
          function automatic block_index_t index_calc(input int w, int n);
            index_calc[0] = '0;
            for (int i = 0; i < n; i++)
              index_calc[i+1] = w / n + {31'h0, (i < (w % n))};
            for (int i = 0; i < n; i++)
              index_calc[i+1] = index_calc[i+1] + index_calc[i];
            return index_calc;
          endfunction
          function automatic logic [31:0] fill_ones();
            fill_ones = '1;
            return fill_ones;
          endfunction
          localparam block_index_t RAM_BLOCK_INDEX = index_calc(WIDTH, NUM_RAM_BLOCKS);
          localparam logic [31:0] FILL32 = fill_ones();
          logic [3:0][7:0] uarr[2:0];
          localparam int U_DIMS = $dimensions(uarr);
          localparam int U_L1 = $left(uarr, 1);
          localparam int U_L2 = $left(uarr, 2);
          localparam int U_L3 = $left(uarr, 3);
          logic [5:2][7:2][9:2] array_dsc;
          int dim = 1;
          int qleft;
          logic [11:0][7:0] d_data = '1, d_data_next;
          logic [3:0] d_used = 4'd1;
          time pEdgeTime[3] = '{-1, -1, -1};
          always_comb begin
            qleft = $left(array_dsc, dim);
            d_data_next = d_data;
            d_data_next[d_used+:4] = 32'd0;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w277.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave277 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.ModuleInst).First();
    var parms = top.GetFieldList("Parameters").ToDictionary(p => p.Name, p => p);
    AssertTrue(parms.TryGetValue("U_DIMS", out var ud) && ud.GetFieldString("VpiValue").EndsWith("3", StringComparison.Ordinal),
        "expected U_DIMS == 3");
    AssertTrue(parms.TryGetValue("U_L1", out var ul1) && ul1.GetFieldString("VpiValue").EndsWith("2", StringComparison.Ordinal),
        "expected U_L1 == 2");
    AssertTrue(parms.TryGetValue("U_L2", out var ul2) && ul2.GetFieldString("VpiValue").EndsWith("3", StringComparison.Ordinal),
        "expected U_L2 == 3");
    AssertTrue(parms.TryGetValue("U_L3", out var ul3) && ul3.GetFieldString("VpiValue").EndsWith("7", StringComparison.Ordinal),
        "expected U_L3 == 7");
    AssertTrue(parms.TryGetValue("FILL32", out var f32) &&
               (f32.GetFieldString("VpiValue").Contains("4294967295", StringComparison.Ordinal) ||
                f32.GetFieldString("VpiValue").Contains("ffffffff", StringComparison.OrdinalIgnoreCase)),
        $"expected FILL32 == 32'hffffffff, got {f32?.GetFieldString("VpiValue")}");
    AssertTrue(parms.ContainsKey("RAM_BLOCK_INDEX"), "expected RAM_BLOCK_INDEX parameter");
    AssertTrue(rt.GetFactory(UhdmObjectType.IndexedPartSelect)
        .Any(ips => ips.GetFieldRef("Width_expr")?.GetFieldString("VpiValue") == "UINT:32"),
        "expected IndexedPartSelect with Width_expr UINT:32");
    AssertTrue(rt.GetFactory(UhdmObjectType.ArrayVar)
        .Any(a => a.Name == "pEdgeTime" && a.GetFieldRef("Expr") is not null),
        "expected pEdgeTime ArrayVar initializer Expr");
});

RunTest("wave278_streaming_repeat_and_negative_slice", () =>
{
    const string src = """
        module t (input logic clk);
          bit [3:0] arr4[];
          bit [159:0] arr160[];
          logic [191:0] packed_192;
          logic [95:0] arr2d_w [1][2];
          bit unpack_sig0[-10:-4];
          bit unpack_sig2[-4:-10];
          initial begin
            arr4 = '{25{4'b1000}};
            arr160 = '{2{160'h0123456789abcdef0123456789abcdef01234567}};
            packed_192 = 192'h123456789abcdef012345678_9abcdef01234567812345678;
            arr2d_w = { >> {packed_192}};
          end
          always @(posedge clk) begin
            unpack_sig0[-7] <= 1'b1;
            unpack_sig0[-6:-4] <= unpack_sig0[-7:-5];
            unpack_sig2[-7] <= 1'b1;
            unpack_sig2[-4:-6] <= unpack_sig2[-5:-7];
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w278.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave278 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var repeatOps = rt.GetFactory(UhdmObjectType.Operation)
        .Where(op => op.GetFieldInt("VpiOpType") == UhdmVpi.VpiMultiConcatOp &&
                     op.GetFieldList("Attributes").Any(a => a.Name == "vfe.pattern.repeat_one"))
        .ToList();
    AssertTrue(repeatOps.Count >= 2, $"expected >= 2 vfe.pattern.repeat_one ops, got {repeatOps.Count}");
    var negArr = rt.GetFactory(UhdmObjectType.ArrayVar).FirstOrDefault(a => a.Name == "unpack_sig0");
    AssertTrue(negArr is not null, "expected unpack_sig0 ArrayVar");
    var negRng = negArr!.GetFieldList("Ranges").FirstOrDefault();
    AssertTrue(negRng?.GetFieldRef("Left_expr")?.GetFieldString("VpiValue") == "INT:-10" &&
               negRng.GetFieldRef("Right_expr")?.GetFieldString("VpiValue") == "INT:-4",
        $"expected signed [-10:-4] range on unpack_sig0");
});

RunTest("wave279_wreal_cont_init_and_array_port", () =>
{
    const string src = """
        module within_range (input wreal vpass, input wreal gnd, output logic out);
          parameter real V_MIN = 0.5;
          wreal in_int = vpass - gnd;
          assign out = (V_MIN <= in_int);
        endmodule
        module wreal_bus (input wreal vin_bus[1:0], output wreal vout0);
          assign vout0 = vin_bus[0];
        endmodule
        module second_level (in, out);
          input in;
          output out;
          wreal out;
          assign out = in ? 1.25 : 2.5;
        endmodule
        module t (input logic clk);
          real vin, gnd;
          wire out;
          wreal vin_upper_bus[1:0];
          wreal vout0;
          wire out2;
          within_range u_wr(.vpass(vin), .gnd(gnd), .out(out));
          wreal_bus u_wb(.vin_bus(vin_upper_bus[1:0]), .vout0(vout0));
          second_level u_sl(.in(clk), .out(out2));
          if (1) begin : g_wr
            wreal g_diff = vin - gnd;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w279.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave279 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var inInt = rt.GetFactory(UhdmObjectType.RealVar).FirstOrDefault(v => v.Name == "in_int");
    AssertTrue(inInt is not null, "expected wreal RealVar in_int");
    AssertTrue(inInt!.GetFieldRef("Expr") is null, "expected in_int startup Expr suppressed");
    AssertTrue(rt.GetFactory(UhdmObjectType.ContAssign)
        .Any(ca => ca.GetFieldBool("VpiNetDeclAssign") && ca.GetFieldRef("Lhs")?.Name == "in_int"),
        "expected ContAssign with VpiNetDeclAssign for in_int");
    var gDiff = rt.GetFactory(UhdmObjectType.RealVar).FirstOrDefault(v => v.Name == "g_diff");
    AssertTrue(gDiff is not null && gDiff.GetFieldRef("Expr") is null, "expected g_diff startup Expr suppressed");
    AssertTrue(rt.GetFactory(UhdmObjectType.ContAssign)
        .Any(ca => ca.GetFieldBool("VpiNetDeclAssign") && ca.GetFieldRef("Lhs")?.Name == "g_diff"),
        "expected ContAssign with VpiNetDeclAssign for g_diff in generate block");
});

RunTest("wave280_vif_dearray_and_param_iface", () =>
{
    const string src = """
        interface Bus #(parameter int W = 1, X = 2);
          logic [W-1:0] data;
        endinterface
        interface BusTyped #(parameter type T);
          T data;
        endinterface
        typedef struct packed { logic x; } my_logic_t;
        interface AXI_BUS_DV;
        endinterface
        package tb_pkg;
          class mon #(parameter int unsigned NoMasters);
            int captured_count;
            function new(virtual AXI_BUS_DV axi_masters_vif[NoMasters-1:0]);
              captured_count = NoMasters;
            endfunction
          endclass
        endpackage
        module t;
          Bus #(6, 3) intf1 ();
          virtual Bus #(6, 3) vintf1 = intf1;
          Bus intf2 ();
          virtual Bus #(.W(1), .X(2)) vintf2 = intf2;
          BusTyped #(my_logic_t) intf3 ();
          virtual BusTyped #(my_logic_t) vintf3 = intf3;
          AXI_BUS_DV master_dv[5:0] ();
          initial begin
            static tb_pkg::mon #(.NoMasters(6)) m = new(master_dv);
            if (vintf1.X != 3) $stop;
            if (vintf2.X != 2) $stop;
            if (m.captured_count != 6) $stop;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w280.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave280 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    // Elaborated interface instances are ModuleInst nodes marked as interfaces.
    var insts = rt.GetFactory(UhdmObjectType.ModuleInst)
        .Where(i => i.GetFieldList("Attributes").Any(a => a.Name == "vfe.interface_inst.1")).ToList();
    var intf1 = insts.FirstOrDefault(i => i.Name == "intf1");
    var intf2 = insts.FirstOrDefault(i => i.Name == "intf2");
    var intf3 = insts.FirstOrDefault(i => i.Name == "intf3");
    AssertTrue(intf1 is not null && intf2 is not null && intf3 is not null, "expected intf1/2/3 interface instances");
    var vintf1 = rt.GetFactory(UhdmObjectType.LogicVar).FirstOrDefault(v => v.Name == "vintf1");
    var vintf2 = rt.GetFactory(UhdmObjectType.LogicVar).FirstOrDefault(v => v.Name == "vintf2");
    var vintf3 = rt.GetFactory(UhdmObjectType.LogicVar).FirstOrDefault(v => v.Name == "vintf3");
    AssertTrue(vintf1 is not null && vintf2 is not null && vintf3 is not null, "expected vintf1/2/3 LogicVar");
    string DefOf(UhdmNode n) { var d = n.GetFieldString("VpiDefName"); return d.Contains('@') ? d[(d.LastIndexOf('@') + 1)..] : d; }
    string TsDef(UhdmNode n) => n.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldString("VpiDefName") ?? "";
    AssertTrue(DefOf(intf1!) == TsDef(vintf1!), $"intf1 ({DefOf(intf1!)}) != vintf1 ({TsDef(vintf1!)})");
    AssertTrue(DefOf(intf2!) == TsDef(vintf2!), $"intf2 ({DefOf(intf2!)}) != vintf2 ({TsDef(vintf2!)})");
    AssertTrue(DefOf(intf3!) == TsDef(vintf3!), $"intf3 ({DefOf(intf3!)}) != vintf3 ({TsDef(vintf3!)})");
});

RunTest("wave281_vif_class_field_and_method_sched", () =>
{
    const string src = """
        interface PBus;
          logic [7:0] addr, data;
        endinterface
        class Clsgen #(type T = logic);
          T x[0:3];
        endclass
        class msg;
          string context_name;
          function void set_context(string name);
            context_name = name;
          endfunction
        endclass
        interface intf (output logic a, output logic b);
          msg m;
          event e;
          task go();
            go_helper();
          endtask
          task go_helper();
            m.set_context("go_helper");
            ->e;
            a <= 1;
          endtask
        endinterface
        class driver;
          virtual intf vif;
          function new(virtual intf vif);
            this.vif = vif;
          endfunction
          task go();
            vif.go();
          endtask
        endclass
        module t;
          PBus ia ();
          virtual PBus va;
          Clsgen #(virtual PBus) gen;
          wire a, b;
          virtual intf vif;
          intf i (a, b);
          initial begin
            driver d;
            va = ia;
            gen = new;
            gen.x[0] = va;
            gen.x[0].addr = 8'h5a;
            vif = t.i;
            t.i.m = new;
            d = new(t.i);
            d.go();
          end
          always @(posedge a) vif.b <= 1;
          always @(*) if (a && b) $finish;
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w281.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "wave281 elaborate failed");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ClassDefn).Any(c => c.Name.Contains("Clsgen") && c.Name.Contains("PBus")),
        "expected specialized Clsgen#(virtual PBus) ClassDefn");
    // A constructor has no receiver object, so every new is a FuncCall.
    AssertTrue(rt.GetFactory(UhdmObjectType.Assignment).Any(a =>
        a.GetFieldRef("Lhs") is { ObjectType: UhdmObjectType.HierPath, Name: "t.i.m" } &&
        a.GetFieldRef("Rhs")?.ObjectType == UhdmObjectType.FuncCall &&
        a.GetFieldRef("Rhs")?.Name == "new"),
        "expected t.i.m = new assignment");
});

RunTest("wave282_gen_class_packed_and_typedef", () =>
{
    const string genSrc = """
        module Child;
          int ch_value;
        endmodule
        module Parent;
          for (genvar i = 0; i < 4; i++) begin : gfor_c
            Child child ();
          end
        endmodule
        module t;
          Parent parent ();
          virtual class ChildAgentBase;
            pure virtual task automatic preload(int value);
            pure virtual function string name();
          endclass
          ChildAgentBase child_agents[4];
          for (genvar i = 0; i < 4; i++) begin : gfor
            class ChildAgent extends ChildAgentBase;
              task automatic preload(int value);
                parent.gfor_c[i].child.ch_value = value;
              endtask
              function string name();
                return $sformatf("%m");
              endfunction
            endclass
            ChildAgent agent = new();
            initial child_agents[i] = agent;
          end
        endmodule
        """;
    var gRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(genSrc, "w282_gen.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(gRes.TryGetValue(out var gdb, out var gErr), gErr?.Message ?? "wave282 gen_class elaborate failed");
    var grt = UhdmDatabase.Load(gdb!.ToPackedBytes());
    var agentDefs = grt.GetFactory(UhdmObjectType.ClassDefn)
        .Where(c => c.Name.Contains("gfor[") && c.Name.EndsWith("::ChildAgent"))
        .ToList();
    AssertEq(4, agentDefs.Count, "expected 4 distinct generate-scoped ChildAgent ClassDefns");
    AssertTrue(agentDefs.All(c => c.GetFieldRef("Extends") is not null), "expected Extends on each ChildAgent");
    AssertTrue(grt.GetFactory(UhdmObjectType.ClassVar).Any(v =>
        v.Name == "agent" && v.GetFieldRef("Expr")?.ObjectType == UhdmObjectType.FuncCall &&
        v.GetFieldRef("Expr")?.Name == "new"),
        "expected agent ClassVar initialized by FuncCall(new)");

    const string packedSrc = """
        module sub;
          parameter WIDTH = 5;
          typedef struct packed { logic [WIDTH-1:0] data; } [15:0] w_t;
          class WrReqQ;
            w_t w;
          endclass
          localparam int WBITS = $bits(w_t);
        endmodule
        module t;
          sub #(.WIDTH(5)) w5 ();
        endmodule
        """;
    var pRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(packedSrc, "w282_packed.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(pRes.TryGetValue(out var pdb, out var pErr), pErr?.Message ?? "wave282 class_packed elaborate failed");
    var prt = UhdmDatabase.Load(pdb!.ToPackedBytes());
    AssertTrue(prt.GetFactory(UhdmObjectType.Parameter).Any(p => p.Name == "WBITS" && p.GetFieldString("VpiValue").EndsWith(":80") || p.Name == "WBITS" && p.GetFieldString("VpiValue").EndsWith(":50")),
        "expected $bits(w_t) == 80");
    AssertTrue(prt.GetFactory(UhdmObjectType.LogicVar).Any(v => v.Name == "w" && v.GetFieldInt("VpiSize") == 80),
        "expected class field w VpiSize == 80");

    const string tdSrc = """
        virtual class C #(
            parameter type T = logic,
            parameter SIZE = 1
        );
          typedef logic [SIZE-1:0] t_vector;
          typedef T t_array[SIZE-1:0];
          typedef struct {
            t_vector m0[2*SIZE-1:0];
            t_array m1;
          } t_struct;
        endclass
        module t;
          initial begin
            C #(bit, 4)::t_struct s0;
            if ($size(s0.m0) != 8) $stop;
            if ($size(s0.m1) != 4) $stop;
            if ($bits(s0.m1[2]) != 1) $stop;
          end
        endmodule
        """;
    var tRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(tdSrc, "w282_td.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(tRes.TryGetValue(out var tdb, out var tErr), tErr?.Message ?? "wave282 class_typedef elaborate failed");
    var trt = UhdmDatabase.Load(tdb!.ToPackedBytes());
    AssertTrue(trt.GetFactory(UhdmObjectType.StructVar).Any(v => v.Name == "s0"),
        "expected StructVar s0");
    AssertTrue(!trt.GetFactory(UhdmObjectType.SysFuncCall).Any(c => c.Name is "$size" or "$bits"),
        "expected $size(s0.m0), $size(s0.m1), $bits(s0.m1[2]) constant-folded");
});

RunTest("wave283_hier_mem_slice_and_static_args", () =>
{
    const string memSrc = """
        module memory #(parameter WORDS = 72, parameter BITS = 72) (input clk);
          reg [BITS-1:0] mem[WORDS-1:0];
          logic [3:0][7:0] pmem[4];
        endmodule
        module t (input clk);
          wire [71:0] ctrl;
          wire [7:0] cl;
          wire [3:0] ph;
          memory #(.WORDS(72)) i_memory (.clk(clk));
          assign ctrl = i_memory.mem[0];
          assign cl = i_memory.mem[0][7:0];
          assign ph = i_memory.pmem[0][1][3:0];
        endmodule
        """;
    var mRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(memSrc, "w283_mem.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(mRes.TryGetValue(out var mdb, out var mErr), mErr?.Message ?? "wave283 mem elaborate failed");
    var mrt = UhdmDatabase.Load(mdb!.ToPackedBytes());
    AssertTrue(mrt.GetFactory(UhdmObjectType.BitSelect).Any(b => b.Name == "i_memory.mem"),
        "expected BitSelect for i_memory.mem[0]");
    AssertTrue(mrt.GetFactory(UhdmObjectType.PartSelect).Any(p =>
        // The selected value is Actual_group. PartSelect has no VpiParent field.
        p.GetFieldRef("Actual_group") is { ObjectType: UhdmObjectType.BitSelect, Name: "i_memory.mem" }),
        "expected PartSelect over BitSelect for i_memory.mem[0][7:0]");

    const string staSrc = """
        module t;
          task t1(output int x);
            x = #1 x + 1;
          endtask
          int result;
          initial begin
            result = 0;
            t1(result);
            fork
              begin
                static int x1 = 1;
                result = x1;
              end
            join_none
          end
        endmodule
        """;
    var sRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(staSrc, "w283_sta.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(sRes.TryGetValue(out var sdb, out var sErr), sErr?.Message ?? "wave283 static_task_args elaborate failed");
    var srt = UhdmDatabase.Load(sdb!.ToPackedBytes());
    AssertTrue(srt.GetFactory(UhdmObjectType.Task).Any(tk => tk.Name == "t1" && !tk.GetFieldBool("VpiAutomatic")),
        "expected t1 VpiAutomatic == false");
    AssertTrue(srt.GetFactory(UhdmObjectType.IntVar).Any(v =>
        v.Name == "x1" && v.GetFieldList("Attributes").Any(a => a.Name == "vfe.static_local.1")),
        "expected x1 inside fork begin to carry vfe.static_local.1");

    const string fcSrc = """
        module t;
          typedef integer q_t[$];
          function void queue_set(ref q_t q);
            // verilator no_inline_task
            q.push_back(42);
          endfunction
          function q_t queue_ret();
            // verilator no_inline_task
            queue_ret = '{101};
          endfunction
          initial begin
            q_t iq;
            queue_set(iq);
            iq = queue_ret();
          end
        endmodule
        """;
    var fcRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(fcSrc, "w283_fc.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(fcRes.TryGetValue(out _, out var fcErr), fcErr?.Message ?? "wave283 func_complex elaborate failed");

    const string vrSrc = """
        module sub (input clk, ref int vr, ref int va[2]);
          always @(posedge clk) begin vr <= 32'h987; va[0] <= 32'ha98; end
        endmodule
        module t (input clk);
          // verilator no_inline_module
          int vr; int va[2];
          task fun_array(ref int af[2], const ref int cf[2]);
            // verilator no_inline_task
            af[0] = cf[0];
          endtask
          initial begin
            int ca[2]; int ra[2];
            ca[0] = 1; fun_array(ra, ca);
          end
          sub sub (.clk, .vr, .va);
        endmodule
        """;
    var vrRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(vrSrc, "w283_vr.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(vrRes.TryGetValue(out _, out var vrErr), vrErr?.Message ?? "wave283 var_ref elaborate failed");
});

RunTest("wave284_covergroup_illegal_methods", () =>
{
    const string badOverride = """
        module t;
          covergroup cg;
            function sample(); endfunction
            function get_coverage(); endfunction
          endgroup
        endmodule
        """;
    var r1 = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(badOverride, "w284_ovr.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(!r1.TryGetValue(out _, out var e1) && e1 is not null && e1.Message.Contains("VFE_COVERGROUP_METHOD"),
        "expected VFE_COVERGROUP_METHOD for function sample()/get_coverage() inside covergroup");

    const string badNew = """
        module t;
          covergroup cg;
            function new(); endfunction
          endgroup
        endmodule
        """;
    var r2 = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(badNew, "w284_new.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(!r2.TryGetValue(out _, out var e2) && e2 is not null && e2.Message.Contains("VFE_COVERGROUP_METHOD"),
        "expected VFE_COVERGROUP_METHOD for function new() inside covergroup");

    const string badInClass = """
        class C;
          int a;
          covergroup cg;
            function void f(); endfunction
          endgroup
        endclass
        module t;
          C c;
        endmodule
        """;
    var r3 = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(badInClass, "w284_cls.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(!r3.TryGetValue(out _, out var e3) && e3 is not null && e3.Message.Contains("VFE_COVERGROUP_METHOD"),
        "expected VFE_COVERGROUP_METHOD for function inside class-embedded covergroup");

    const string goodCg = """
        module t (input clk, input logic [3:0] a);
          covergroup cg @(posedge clk);
            coverpoint a;
          endgroup
          cg the_cg = new;
        endmodule
        """;
    var r4 = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(goodCg, "w284_ok.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(r4.TryGetValue(out _, out var e4), e4?.Message ?? "expected valid covergroup to elaborate cleanly");
});

RunTest("wave285_net_alias_chains", () =>
{
    const string okSrc = """
        module t (input logic x, output logic y);
          wire [7:0] a, b, c;
          alias a = b = c;
          assign a = {8{x}};
          assign y = c[0];
          generate
            if (1) begin : g
              wire g1, g2;
              alias g1 = g2;
              assign g1 = x;
            end
          endgenerate
        endmodule
        """;
    var okRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(okSrc, "w285_ok.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(okRes.TryGetValue(out var design, out var err) && design is not null, err?.Message ?? "expected net alias chain to elaborate");
    var top = design!.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules")[0];
    var aliasConts = top.GetFieldList("Cont_assigns").Where(c => c.GetFieldString("VpiValue") == "alias").ToList();
    AssertTrue(aliasConts.Count == 2, $"expected 2 alias ContAssign links for 3-net chain, got {aliasConts.Count}");

    const string badWidthSrc = """
        module t;
          wire [7:0] a;
          wire [3:0] b;
          alias a = b;
        endmodule
        """;
    var badWidth = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(badWidthSrc, "w285_w.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(!badWidth.TryGetValue(out _, out var we) && we is not null && we.Message.Contains("VFE_UNSUPPORTED_NET_ALIAS"),
        "expected VFE_UNSUPPORTED_NET_ALIAS for mismatched width alias");

    const string badVarSrc = """
        module t;
          logic a, b;
          alias a = b;
        endmodule
        """;
    var badVar = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(badVarSrc, "w285_v.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(!badVar.TryGetValue(out _, out var ve) && ve is not null && ve.Message.Contains("VFE_UNSUPPORTED_NET_ALIAS"),
        "expected VFE_UNSUPPORTED_NET_ALIAS for non-net variable alias");
});

RunTest("wave286_real_param_and_shortreal", () =>
{
    const string src = """
        module demo_001 (output [7:0] y1, y2, y3, y4);
          localparam [7:0] P1 = 123.45;
          localparam real P2 = 123.45;
          localparam real P3 = 123;
          localparam P4 = 123.45;
          assign y1 = P1 + 0.2;
          assign y2 = P2 + 0.2;
          assign y3 = P3 + 0.2;
          assign y4 = P4 + 0.2;
        endmodule
        module t (output [7:0] y1, y2, y3, y4, output [31:0] z1, output [63:0] rb);
          shortreal r;
          real r2;
          demo_001 d1 (.y1(y1), .y2(y2), .y3(y3), .y4(y4));
          assign z1 = 1 ? 1 ? -1 : 'd0 : 0.0;
          initial begin
            r = $bitstoshortreal($shortrealtobits(1.414));
            rb = $realtobits(r);
            r2 = $bitstoreal(rb);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w286.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var design, out var err) && design is not null, err?.Message ?? "expected Wave 286 module to elaborate");
    var top = design!.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules")[0];
    var d1 = top.GetFieldList("Modules").Single(m => m.Name == "d1");
    var parms = d1.GetFieldList("Parameters").ToDictionary(p => p.Name);
    AssertTrue(parms["P1"].GetFieldRef("Expr")?.GetFieldString("VpiValue")?.StartsWith("REAL:", StringComparison.Ordinal) != true,
        "localparam [7:0] P1 = 123.45 must be integral, not real");
    AssertTrue(parms["P4"].GetFieldRef("Expr")?.GetFieldString("VpiValue")?.StartsWith("REAL:", StringComparison.Ordinal) == true,
        "untyped localparam P4 = 123.45 must preserve real value");
});

RunTest("wave287_vif_proto_bind_and_iface_array_params", () =>
{
    const string src = """
        interface PBus;
          logic [7:0] addr;
        endinterface
        interface QBus (input logic k);
          logic data;
          logic [7:0] arr[0:1];
        endinterface
        class Clsgen #(type T = logic);
          T x[0:3];
        endclass
        interface test_if #(parameter integer FOO = 1);
          logic data;
          localparam integer BAR = FOO + 1;
          modport mp(output data);
        endinterface
        interface b_if;
          int x = 1;
        endinterface
        module bound_m;
        endmodule
        module child_d;
          bound_m i_bound ();
        endmodule
        module child_c;
          genvar gi;
          generate
            for (gi = 0; gi < 1; gi++) begin : second_gen
              child_d i_d ();
            end
          endgenerate
        endmodule
        module param_m #(parameter p = 1) ();
        endmodule
        module testmod (
            input logic clk,
            test_if.mp intf_array[1:0],
            output int out_foo,
            output int out_bar
        );
          localparam THE_ARRAY_FOO = intf_array[0].FOO;
          localparam THE_ARRAY_BAR = intf_array[0].BAR;
          always @(posedge clk) begin
            out_foo <= intf_array[0].FOO + THE_ARRAY_FOO;
            out_bar <= intf_array[0].BAR + THE_ARRAY_BAR;
          end
        endmodule
        module t (input logic clk, output int out_foo, output int out_bar);
          PBus p0 ();
          virtual PBus vp;
          Clsgen #(virtual PBus) gen;
          test_if #(.FOO(7)) array_interface[1:0] ();
          testmod tm (.clk(clk), .intf_array(array_interface), .out_foo(out_foo), .out_bar(out_bar));
          bind param_m b_if if_bind ();
          bind bound_m b_if if_bind_g ();
          param_m #(.p(2)) pm ();
          child_c ic ();
          initial begin
            gen = new;
            vp = p0;
            gen.x[0] = vp;
            gen.x[0].addr = 8'ha5;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w287.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var design, out var err) && design is not null, err?.Message ?? "expected Wave 287 design to elaborate");
    var dnode = design!.GetFactory(UhdmObjectType.Design).Single();
    var qbus = dnode.GetFieldList("AllInterfaces").FirstOrDefault(i => i.DefName.EndsWith("QBus", StringComparison.Ordinal));
    // Nothing instantiates QBus or names it in a virtual interface, so it is not
    // part of the design. unreferenced_and_referenced_interface_prototypes
    // checks that a referenced one keeps its members.
    AssertTrue(qbus is null, "QBus is unused and needs no prototype");
    var top = dnode.GetFieldList("TopModules")[0];
    var pm = top.GetFieldList("Modules").Single(m => m.Name == "pm");
    AssertTrue(pm.GetFieldList("Modules").Any(m => m.Name == "if_bind"), "expected bind target on parameterized module pm");
});

RunTest("wave288_xhier_tri_and_cont_concat_unpack", () =>
{
    const string src = """
        interface ifc;
          wire [1:0] w;
          logic en;
          logic [1:0] wint;
          assign w = en ? wint : 2'bzz;
        endinterface
        module driver (ifc io, input logic [1:0] din);
          assign io.w = din;
        endmodule
        module t_tri2 (output t2, input d, input oe);
          tri1 t2;
          bufif1 (t2, d, oe);
        endmodule
        module t (input logic clk, input logic [1:0] va, input logic [1:0] vc, input logic d, input logic oe);
          wire [31:0] arr[0:7];
          assign arr[0:7] = {
            {16'hffff, 16'h0000},
            {16'h0000, 16'h0000},
            {16'h0a0a, 16'h0000},
            {16'ha0a0, 16'h0000},
            {16'hffff, 16'h0000},
            {16'h0000, 16'h0000},
            {16'h0a0a, 16'h0000},
            {16'ha0a0, 16'h0000}
          };
          wire [31:0] rarr[0:3];
          assign rarr[0:3] = {2{{16'hffff, 16'h0000}, {16'h0a0a, 16'h0000}}};
          ifc u_a();
          ifc u_c();
          assign u_a.w = va;
          driver u_drv (.io(u_c), .din(vc));
          tri t2;
          t_tri2 u_t2 (.t2(t2), .d(d), .oe(oe));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w288.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var design, out var err) && design is not null, err?.Message ?? "expected Wave 288 design to elaborate");
    var top = design!.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules")[0];
    var conts = top.GetFieldList("Cont_assigns");
    var arrCa = conts.Single(c => c.GetFieldRef("Lhs")?.Name == "arr");
    var arrRhs = arrCa.GetFieldRef("Rhs");
    AssertTrue(arrRhs is not null && arrRhs.GetFieldInt("VpiOpType") == UhdmVpi.VpiConcatOp,
        "expected arr[0:7] RHS to remain VpiConcatOp");
    AssertTrue(arrRhs!.GetFieldList("Operands").Count == 8,
        $"expected 8 unflattened elements for arr[0:7], got {arrRhs.GetFieldList("Operands").Count}");
    var rarrCa = conts.Single(c => c.GetFieldRef("Lhs")?.Name == "rarr");
    var rarrRhs = rarrCa.GetFieldRef("Rhs");
    AssertTrue(rarrRhs is not null && rarrRhs.GetFieldInt("VpiOpType") == UhdmVpi.VpiMultiConcatOp,
        "expected rarr[0:3] RHS to emit VpiMultiConcatOp");
    AssertTrue(rarrRhs!.GetFieldList("Operands")[1].GetFieldList("Operands").Count == 2,
        "expected inner replicated unpacked concat to keep 2 unflattened elements");
    var uT2 = top.GetFieldList("Modules").Single(m => m.Name == "u_t2");
    var t2Net = uT2.GetFieldList("Nets").Single(n => n.Name == "t2");
    AssertTrue(t2Net.GetFieldInt("VpiNetType") == UhdmVpi.VpiTri1,
        "expected non-ANSI output t2; tri1 t2; to preserve VpiTri1");
});

RunTest("wave289_packed_sysfunct_type_param_and_select", () =>
{
    const string src = """
        package some_package;
          typedef logic [15:0] two_bytes_t;
        endpackage
        module foo #(parameter type bar = logic) (output int bar_size);
          localparam baz = $bits(bar);
          assign bar_size = baz;
        endmodule
        module t (input logic clk, input integer dim, input logic [31:0] in_v, input logic [2:0] cnt, input logic signed [3:0] sidx);
          localparam WA = 4, WB = 6, WC = 8;
          logic [WA+1:2][WB+1:2][WC+1:2] array_dsc;
          int q_left = $left(array_dsc, dim);
          int q_elem = $left(array_dsc[2], dim);
          int q_half = $size(array_dsc[WA/2+1:2], dim);
          typedef struct packed { logic a; logic b; } some_struct_t;
          int bar_size4, bar_size5, bar_size6;
          foo #(.bar(some_struct_t[7:0])) fi4 (.bar_size(bar_size4));
          foo #(.bar(some_struct_t[2:0][5:0])) fi5 (.bar_size(bar_size5));
          foo #(.bar(some_package::two_bytes_t[4-1:0])) fi6 (.bar_size(bar_size6));
          logic [7:0][30:0] q;
          logic [30:0] qu = q[3'd2 - cnt];
          logic [30:0] qs = q[sidx];
          reg [83:4] from, to;
          reg [6:0] bitn;
          reg [23:0] a;
          reg [3:0] b;
          always @* begin
            to = from;
            to[bitn+:4] = 4'd3;
            to[bitn-:4] = 4'd3;
            a[3*(b[2:0]+0)+:3] = 3'd7;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w289.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var design, out var err) && design is not null, err?.Message ?? "expected Wave 289 design to elaborate");
    var top = design!.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules")[0];
    var mods = top.GetFieldList("Modules").ToDictionary(m => m.Name);
    AssertTrue(mods["fi4"].GetFieldList("Parameters").Single(p => p.Name == "baz").GetFieldRef("Expr")?.GetFieldString("VpiValue") == "INT:16",
        "expected fi4 baz == 16");
    AssertTrue(mods["fi5"].GetFieldList("Parameters").Single(p => p.Name == "baz").GetFieldRef("Expr")?.GetFieldString("VpiValue") == "INT:36",
        "expected fi5 baz == 36");
    AssertTrue(mods["fi6"].GetFieldList("Parameters").Single(p => p.Name == "baz").GetFieldRef("Expr")?.GetFieldString("VpiValue") == "INT:64",
        "expected fi6 baz == 64");
    var qsVar = top.GetFieldList("Variables").Single(v => v.Name == "qs");
    var qsExpr = qsVar.GetFieldRef("Expr");
    AssertTrue(qsExpr?.ObjectType == UhdmObjectType.IndexedPartSelect, "expected q[sidx] to lower to IndexedPartSelect");
    var qsBase = qsExpr!.GetFieldRef("Base_expr");
    AssertTrue(qsBase?.ObjectType == UhdmObjectType.Operation &&
        qsBase.GetFieldList("Operands")[1].GetFieldString("VpiValue")?.StartsWith("INT:", StringComparison.Ordinal) == true,
        "expected signed 32-bit stride constant INT:31 on multi-dim packed IndexedPartSelect");
});

RunTest("wave290_inferred_disable_genblk_and_signed5", () =>
{
    const string src = """
        module show #(parameter LINE = 0) (); endmodule
        module Sub (output logic d);
          initial d = $inferred_disable;
        endmodule
        module t (input logic clk, input logic [7:0] a, input logic [7:0] b, output logic [63:0] out, output logic [63:0] out2);
          int cyc;
          logic sub_d;
          Sub sub (.d(sub_d));
          default disable iff (cyc[0]);
          int a0_false, a1_false, a2_false;
          a0 : assert property (@(posedge clk) disable iff (cyc[0]) (cyc < 4 || cyc > 9)) else a0_false = a0_false + 1;
          a1 : assert property (@(posedge clk) disable iff ($inferred_disable) (cyc < 4 || cyc > 9)) else a1_false = a1_false + 1;
          a2 : assert property (@(posedge clk) (cyc < 4 || cyc > 9)) else a2_false = a2_false + 1;
          generate
            begin : direct_ignored
              show #(1) show1 ();
              if (1) begin
                show #(2) show2 ();
              end
            end
            begin : case_named_counts
              case (1)
                0: begin : subnamed show #(3) show1a (); end
                1: begin : subnamed show #(4) show1b (); end
              endcase
              if (1) begin
                show #(5) show2 ();
              end
            end
            begin : if_direct_counts
              if (0);
              else if (0);
              else if (1) show #(6) show1 ();
              if (1) begin
                show #(7) show2 ();
              end
            end
          endgenerate
          and u0a[7:0] (out[7:0], a[7:0], b[7:0]), u0b[7:0] (out2[7:0], a[7:0], b[7:0]);
          and u1a[7:0] (out[15:8], a[0], b[7:0]), u1b[7:0] (out2[15:8], a[0], b[7:0]);
          nand u3a[7:0] (out[31:24], a[0], b[7:0]), u3b[7:0] (out2[31:24], a[0], b[7:0]);
          or u4a[7:0] (out[39:32], a[0], b[7:0]), u4b[7:0] (out2[39:32], a[0], b[7:0]);
          nor u5a[7:0] (out[47:40], a[0], b[7:0]), u5b[7:0] (out2[47:40], a[0], b[7:0]);
          xor u6a[7:0] (out[55:48], a[0], b[7:0]), u6b[7:0] (out2[55:48], a[0], b[7:0]);
          xnor u7a[7:0] (out[63:56], a[0], b[7:0]), u7b[7:0] (out2[63:56], a[0], b[7:0]);
          logic [31:0] w32_u = 32'(signed'({4'b0011, 5'b10000}) << 3);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w290.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var design, out var err) && design is not null, err?.Message ?? "expected Wave 290 design to elaborate");
    var top = design!.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules")[0];
    var a1 = top.GetFieldList("Assertions").Single(a => a.Name == "a1");
    var a1Dis = a1.GetFieldRef("VpiProperty")?.GetFieldRef("VpiDisableCondition");
    AssertTrue(a1Dis is not null && a1Dis.ObjectType == UhdmObjectType.BitSelect,
        "expected a1 $inferred_disable to resolve to default disable cyc[0] BitSelect");
    var gsArrays = top.GetFieldList("Gen_scope_arrays").ToDictionary(g => g.Name);
    var di = gsArrays["direct_ignored"].GetFieldList("Gen_scopes")[0];
    AssertTrue(di.GetFieldList("Gen_scope_arrays").Any(g => g.Name == "genblk1"),
        "expected direct_ignored child if(1) to be named genblk1 (per-scope counter)");
    var cnc = gsArrays["case_named_counts"].GetFieldList("Gen_scopes")[0];
    AssertTrue(cnc.GetFieldList("Gen_scope_arrays").Any(g => g.Name == "subnamed"),
        "expected matched case branch to be named subnamed");
    AssertTrue(cnc.GetFieldList("Gen_scope_arrays").Any(g => g.Name == "genblk2"),
        "expected case_named_counts trailing if(1) to be named genblk2");
    AssertTrue(top.GetFieldList("Primitives").Count == 112,
        $"expected 112 primitive gate instances (14*8), got {top.GetFieldList("Primitives").Count}");
});

RunTest("wave291_covergroup_new_and_vif_sched", () =>
{
    const string src = """
        interface Bus;
          logic [15:0] data;
        endinterface
        interface my_if;
          logic clk_active = 0;
          realtime clk_period = 0;
          always @* begin
            if (clk_active && clk_period == 0.0) begin
              automatic process p = process::self();
              if (p == null) $stop;
            end
          end
        endinterface
        module t (input logic clk, input logic [7:0] cyc, input logic toggle);
          covergroup counter1 @(posedge clk);
            cp: coverpoint cyc;
            tg: coverpoint toggle { bins off = {0}; bins on = {1}; }
          endgroup
          counter1 c1 = new();
          Bus intf1();
          virtual Bus vif1 = intf1;
          int combo_timing_count = 0;
          my_if mif();
          always @* begin
            combo_timing_count = combo_timing_count + 1;
            #1;
          end
          always @(intf1.data) begin
            $display("%h", intf1.data);
          end
          always @(vif1.data) begin
            $display("%h", vif1.data);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w291.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var design, out var err) && design is not null, err?.Message ?? "expected Wave 291 design to elaborate");
    var dnode = design!.GetFactory(UhdmObjectType.Design).Single();
    var cgDef = dnode.GetFieldList("AllClasses").FirstOrDefault(c => c.Name.EndsWith("counter1", StringComparison.Ordinal));
    AssertTrue(cgDef is not null && cgDef.GetFieldList("Task_funcs").Any(f => f.Name == "new") &&
        cgDef.GetFieldList("Task_funcs").Any(f => f.Name == "sample"),
        "expected counter1 covergroup ClassDefn stub with new() and sample()");
    var top = dnode.GetFieldList("TopModules")[0];
    var c1Var = top.GetFieldList("Variables").Single(v => v.Name == "c1");
    AssertTrue(c1Var.ObjectType == UhdmObjectType.ClassVar, "expected c1 to elaborate as ClassVar");
});

RunTest("wave292_four_state_select_and_cast", () =>
{
    const string src = """
        module t (
            input logic [2:0] idx,
            input logic [7:4] a_in,
            input logic [0:7] b_in,
            input logic [-1:-4] c_in,
            output logic o_bit,
            output logic [1:0] o_part,
            output logic [1:0] o_ips_a,
            output logic [1:0] o_ips_b,
            output logic [1:0] o_ips_c,
            output logic [7:4] a_out,
            output logic [0:7] b_out,
            output logic [-1:-4] c_out,
            output logic [7:0] x_cast
        );
          logic [7:0][30:0] md;
          always_comb begin
            o_bit = a_in[5];
            o_part = b_in[2:3];
            o_ips_a = a_in[idx+:2];
            o_ips_b = b_in[idx+:2];
            o_ips_c = c_in[-2-:2];
            a_out = a_in;
            a_out[idx+:2] = 2'b1x;
            b_out = b_in;
            b_out[2:3] = 2'b0z;
            c_out = c_in;
            c_out[-2-:2] = 2'bx1;
            x_cast = 8'(4'b10xz);
          end
          logic [30:0] md_sel;
          assign md_sel = md[idx];
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w292.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var design, out var err) && design is not null, err?.Message ?? "expected Wave 292 design to elaborate");
    var rt = UhdmDatabase.Load(design!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules")[0];
    var ports = top.GetFieldList("Variables").ToDictionary(v => v.Name);
    AssertTrue(ports.ContainsKey("a_out") && ports.ContainsKey("b_out") && ports.ContainsKey("c_out"),
        "expected non-zero/ascending/negative-bound vector ports");
    var mdSel = top.GetFieldList("Cont_assigns").Single(c => c.GetFieldRef("Lhs")?.Name == "md_sel").GetFieldRef("Rhs");
    AssertTrue(mdSel?.ObjectType == UhdmObjectType.IndexedPartSelect,
        "expected multi-dim packed md[idx] to lower to IndexedPartSelect");
});

RunTest("wave293_real_and_typedef_cast_const_eval", () =>
{
    const string src = """
        module t;
          typedef bit bit_q_t[$];
          localparam real RP_U96 = real'(96'hf0000000_00000000_00000000);
          localparam real RP_S96 = real'(96'shf0000000_00000000_00000000);
          real r_s4, r_u96, r_s96;
          bit_q_t q;
          initial begin
            r_s4 = real'(4'sb1111);
            r_u96 = real'(96'hf0000000_00000000_00000000);
            r_s96 = real'(96'shf0000000_00000000_00000000);
            q = bit_q_t'(4'he);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w293.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var design, out var err) && design is not null, err?.Message ?? "expected Wave 293 design to elaborate");
    var top = design!.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules")[0];
    var pmap = top.GetFieldList("Parameters").ToDictionary(p => p.Name);
    AssertTrue(pmap["RP_U96"].GetFieldString("VpiValue").StartsWith("REAL:", StringComparison.Ordinal) &&
               !pmap["RP_U96"].GetFieldString("VpiValue").Contains(":0", StringComparison.Ordinal),
        $"expected non-zero wide unsigned real localparam, got {pmap["RP_U96"].GetFieldString("VpiValue")}");
    AssertTrue(pmap["RP_S96"].GetFieldString("VpiValue").StartsWith("REAL:-", StringComparison.Ordinal),
        $"expected negative wide signed real localparam, got {pmap["RP_S96"].GetFieldString("VpiValue")}");
    var stmts = top.GetFieldList("Process")[0].GetFieldRef("Stmt")!.GetFieldList("Stmts");
    var rS4 = stmts[0].GetFieldRef("Rhs")!;
    AssertTrue(rS4.ObjectType == UhdmObjectType.Operation && rS4.GetFieldInt("VpiOpType") == UhdmVpi.VpiCastOp,
        "expected real'(4'sb1111) to remain VpiCastOp rather than folding to unsigned int");
    var qCast = stmts[3].GetFieldRef("Rhs")!;
    AssertTrue(qCast.ObjectType == UhdmObjectType.Operation && qCast.GetFieldInt("VpiOpType") == UhdmVpi.VpiCastOp &&
               qCast.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldInt("VpiArrayType") == UhdmVpi.VpiQueueArray,
        "expected bit_q_t'(4'he) to retain VpiCastOp with VpiQueueArray ArrayTypespec");
});

RunTest("wave294_ansi_output_net_init_and_unconnected_drive", () =>
{
    const string src = """
        module Test (
            output wire out1 = 1'b1,
            output integer out18 = 32'h18,
            output var out1b = 1'b1,
            output var logic out19 = 1'b1
        );
        endmodule
        `unconnected_drive pull0
        module sub_0 (input i, output wire o_0);
          assign o_0 = i;
        endmodule
        `unconnected_drive pull1
        module sub_1 (input i, output wire o_1);
          assign o_1 = i;
        endmodule
        module t;
          wire out1, out1b, out19, o_0, o_1;
          integer out18;
          Test test (.out1(out1), .out18(out18), .out1b(out1b), .out19(out19));
          sub_0 u0 (.o_0(o_0));
          sub_1 u1 (.o_1(o_1));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w294.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var design, out var err) && design is not null, err?.Message ?? "expected Wave 294 design to elaborate");
    var top = design!.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules")[0];
    var mods = top.GetFieldList("Modules").ToDictionary(m => m.Name);
    var testMod = mods["test"];
    AssertTrue(testMod.GetFieldList("Cont_assigns").Any(c => c.GetFieldRef("Lhs")?.Name == "out1"),
        "expected ContAssign driving ANSI output wire initializer out1 = 1'b1");
    var testVars = testMod.GetFieldList("Variables").ToDictionary(v => v.Name);
    AssertTrue(testVars["out18"].GetFieldRef("Expr") is not null &&
               testVars["out1b"].GetFieldRef("Expr") is not null &&
               testVars["out19"].GetFieldRef("Expr") is not null,
        "expected Expr initializers on out18, out1b, and out19");
    var u0In = mods["u0"].GetFieldList("Ports").Single(p => p.Name == "i").GetFieldRef("High_conn");
    var u1In = mods["u1"].GetFieldList("Ports").Single(p => p.Name == "i").GetFieldRef("High_conn");
    AssertTrue(u0In?.ObjectType == UhdmObjectType.Constant && u0In.GetFieldString("VpiValue").EndsWith(":0", StringComparison.Ordinal),
        "expected `unconnected_drive pull0 on sub_0.i");
    AssertTrue(u1In?.ObjectType == UhdmObjectType.Constant && u1In.GetFieldString("VpiValue").EndsWith(":1", StringComparison.Ordinal),
        "expected `unconnected_drive pull1 on sub_1.i");
});

RunTest("wave295_unformatted_uz_and_autoflush_locks", () =>
{
    const string src = """
        module t;
          integer fd, rc;
          byte b;
          logic [31:0] w;
          string su, sz;
          initial begin
            fd = $fopen("out.bin", "wb");
            $fwrite(fd, "%u", 32'd0);
            $fwrite(fd, "%z", w);
            su = $sformatf("%u", 8'ha5);
            sz = $sformatf("%z", w);
            $fclose(fd);
            fd = $fopen("out.bin", "rb");
            rc = $fscanf(fd, "%u", w);
            rc = $fscanf(fd, "%z", b);
            $fclose(fd);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w295.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var design, out var err) && design is not null, err?.Message ?? "expected Wave 295 design to elaborate");
    var rt = UhdmDatabase.Load(design!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules")[0];
    var stmts = top.GetFieldList("Process")[0].GetFieldRef("Stmt")!.GetFieldList("Stmts");
    AssertTrue(stmts.Count >= 8, $"expected at least 8 statements for %u/%z IO lock, got {stmts.Count}");
});

RunTest("wave296_dynamic_queue_ternary_and_bounded_queue", () =>
{
    const string src = """
        module t (input logic clk, input logic sel);
          int a[4] = '{1, 2, 3, 4};
          int b[4] = '{5, 6, 7, 8};
          int d1[] = '{1, 2};
          int d2[] = '{3, 4};
          int d_out[];
          int q1[$] = '{10, 20};
          int q2[$] = '{30, 40};
          int q_out[$];
          int qi[$:5];
          always_ff @(posedge clk) begin
            a[1:3] <= b[0:2];
            d_out = sel ? d1 : d2;
            q_out = sel ? q1 : q2;
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w296.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var design, out var err) && design is not null, err?.Message ?? "expected Wave 296 design to elaborate");
    var rt = UhdmDatabase.Load(design!.ToPackedBytes());
    var top = rt.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules")[0];
    var qi = top.GetFieldList("Variables").Single(v => v.Name == "qi");
    var rng = qi.GetFieldList("Ranges").Single();
    AssertTrue(qi.GetFieldInt("VpiArrayType") == UhdmVpi.VpiQueueArray &&
               rng.GetFieldRef("Left_expr")?.GetFieldString("VpiValue").EndsWith(":0", StringComparison.Ordinal) == true &&
               rng.GetFieldRef("Right_expr")?.GetFieldString("VpiValue").EndsWith(":5", StringComparison.Ordinal) == true,
        "expected int qi[$:5] to emit VpiQueueArray with [0:5] max-index range (IEEE 1800-2023 §7.10.1)");
});

RunTest("wave297_class_method_name_collision_and_event_trigger", () =>
{
    const string clsSrc = """
        class setup_coefficients;
          static function int create();
            return 1;
          endfunction
        endclass
        class biquad_vseq;
          int c_setup = setup_coefficients::create();
          function void setup_coefficients();
          endfunction
        endclass
        """;
    var clsRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(clsSrc, "w297_cls.sv")],
        new ElaborationOptions());
    AssertTrue(clsRes.TryGetValue(out var clsDesign, out var clsErr) && clsDesign is not null,
        clsErr?.Message ?? "expected Wave 297 class-only design to elaborate");
    var clsRt = UhdmDatabase.Load(clsDesign!.ToPackedBytes());
    var clsDefns = clsRt.GetFactory(UhdmObjectType.ClassDefn);
    AssertTrue(clsDefns.Count == 2, $"expected 2 ClassDefn nodes, got {clsDefns.Count}");
    var biquad = clsDefns.Single(c => c.Name == "biquad_vseq");
    var cSetup = biquad.GetFieldList("Variables").Single(v => v.Name == "c_setup");
    var initCall = cSetup.GetFieldRef("Expr");
    AssertTrue(initCall is not null && initCall.ObjectType == UhdmObjectType.FuncCall &&
               initCall.GetFieldRef("Function")?.Name == "create",
        "expected setup_coefficients::create() to bind despite method setup_coefficients()");

    const string evSrc = """
        package my_pkg;
          class my_driver;
            event my_event;
          endclass
        endpackage
        module t(input logic sig);
          my_pkg::my_driver drv;
          int cnt;
          always @(drv.my_event) cnt++;
          always @(drv.my_event or sig) cnt++;
        endmodule
        """;
    var evRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(evSrc, "w297_ev.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(evRes.TryGetValue(out var evDesign, out var evErr) && evDesign is not null,
        evErr?.Message ?? "expected Wave 297 class event trigger design to elaborate");
    var evRt = UhdmDatabase.Load(evDesign!.ToPackedBytes());
    var top = evRt.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules")[0];
    AssertTrue(top.GetFieldList("Process").Count == 2, "expected 2 always processes waiting on drv.my_event");
});

RunTest("wave298_pkg_unit_iface_array_param_and_struct_queues", () =>
{
    const string pkgSrc = """
        typedef int my_type;
        class my_class;
          static int a = 1;
        endclass
        function int get_val;
          return 2;
        endfunction
        package my_pkg;
          int my_type_size = $bits(my_type);
          int my_class_a = my_class::a;
          int get_val_result = get_val();
        endpackage
        package overwriting_pkg;
          typedef logic [9:0] my_type;
          class my_class;
            static int a = 2;
          endclass
          function int get_val;
            return 3;
          endfunction
          int my_type_size = $bits(my_type);
          int my_class_a = my_class::a;
          int get_val_result = get_val();
        endpackage
        module t;
          int x = my_pkg::my_class_a + overwriting_pkg::my_class_a + my_pkg::my_type_size +
                  overwriting_pkg::my_type_size + my_pkg::get_val_result + overwriting_pkg::get_val_result;
        endmodule
        """;
    var pkgRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(pkgSrc, "w298_pkg.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(pkgRes.TryGetValue(out var pkgDesign, out var pkgErr) && pkgDesign is not null,
        pkgErr?.Message ?? "expected Wave 298 package/$unit design to elaborate");
    var pkgRt = UhdmDatabase.Load(pkgDesign!.ToPackedBytes());
    var allPkgs = pkgRt.GetFactory(UhdmObjectType.Design).Single().GetFieldList("AllPackages");
    var myPkg = allPkgs.Single(p => p.Name == "my_pkg");
    var ovPkg = allPkgs.Single(p => p.Name == "overwriting_pkg");
    var myClsA = myPkg.GetFieldList("Variables").Single(v => v.Name == "my_class_a").GetFieldRef("Expr")?.GetFieldRef("Actual_group");
    var ovClsA = ovPkg.GetFieldList("Variables").Single(v => v.Name == "my_class_a").GetFieldRef("Expr")?.GetFieldRef("Actual_group");
    AssertTrue(myClsA is not null && ovClsA is not null && !ReferenceEquals(myClsA, ovClsA),
        "expected my_pkg::my_class_a and overwriting_pkg::my_class_a to bind to distinct static properties");

    const string ifSrc = """
        interface test_if #(parameter integer FOO = 1);
          logic data;
          localparam integer BAR = FOO + 1;
          modport mp(output data);
        endinterface
        module testmod(input logic clk, test_if.mp intf_array[1:0]);
          localparam THE_ARRAY_FOO = intf_array[0].FOO;
          localparam THE_ARRAY_BAR = intf_array[0].BAR;
          int obs;
          always @(posedge clk) begin
            obs <= THE_ARRAY_FOO + THE_ARRAY_BAR + intf_array[0].FOO + intf_array[0].BAR;
          end
        endmodule
        module t(input logic clk);
          test_if #(.FOO(7)) array_interface[1:0] ();
          testmod u(.clk(clk), .intf_array(array_interface));
        endmodule
        """;
    var ifRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(ifSrc, "w298_if.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(ifRes.TryGetValue(out var ifDesign, out var ifErr) && ifDesign is not null,
        ifErr?.Message ?? "expected Wave 298 interface array param design to elaborate");
    var ifRt = UhdmDatabase.Load(ifDesign!.ToPackedBytes());
    AssertTrue(ifRt.GetFactory(UhdmObjectType.HierPath).Count(h => h.Name.Contains(".FOO", StringComparison.Ordinal) || h.Name.Contains(".BAR", StringComparison.Ordinal)) == 0,
        "expected intf_array[0].FOO/BAR to fold cleanly instead of remaining unresolved HierPath nodes");

    const string qSrc = """
        module t;
          typedef struct { int b[$]; } st_t;
          typedef struct { int v; } st_in_t;
          function automatic st_t bar();
            for (int i = 0; i < 4; ++i) bar.b.push_back(i);
          endfunction
          st_t res;
          st_in_t q[$];
          initial begin
            res = bar();
            q.push_back(st_in_t'{15});
            q[0].v++;
          end
        endmodule
        """;
    var qRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(qSrc, "w298_q.sv")],
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(qRes.TryGetValue(out var qDesign, out var qErr) && qDesign is not null,
        qErr?.Message ?? "expected Wave 298 queue struct design to elaborate");
    var qRt = UhdmDatabase.Load(qDesign!.ToPackedBytes());
    AssertTrue(qRt.GetFactory(UhdmObjectType.MethodFuncCall).Count + qRt.GetFactory(UhdmObjectType.MethodTaskCall).Count >= 2,
        "expected push_back calls on bar.b and q to elaborate as method calls");
});

RunTest("wave299_language_versions_and_cli_options", () =>
{
    (string Spec, LanguageVersion Lang, KeywordVersion Kw)[] specs =
    [
        ("1364-1995", LanguageVersion.V1364_2005, KeywordVersion.V1364_1995),
        ("1364-2001-noconfig", LanguageVersion.V1364_2005, KeywordVersion.V1364_2001NoConfig),
        ("1364-2001", LanguageVersion.V1364_2005, KeywordVersion.V1364_2001),
        ("1364-2005", LanguageVersion.V1364_2005, KeywordVersion.V1364_2005),
        ("1800-2005", LanguageVersion.V1800_2017, KeywordVersion.V1800_2005),
        ("1800-2009", LanguageVersion.V1800_2017, KeywordVersion.V1800_2009),
        ("1800-2012", LanguageVersion.V1800_2017, KeywordVersion.V1800_2012),
        ("1800-2017", LanguageVersion.V1800_2017, KeywordVersion.V1800_2017),
        ("1800-2023", LanguageVersion.V1800_2023, KeywordVersion.V1800_2023),
    ];
    foreach (var (spec, lang, kw) in specs)
    {
        var parsed = LexerFacts.ParseLanguageSpec(spec);
        AssertTrue(parsed == (lang, kw), $"expected ParseLanguageSpec('{spec}') to return ({lang}, {kw})");
    }
    AssertTrue(LexerFacts.ParseLanguageSpec("invalid-std") is null, "expected invalid language spec to return null");

    var v2001Opts = new ParseOptions
    {
        LanguageVersion = LanguageVersion.V1364_2005,
        Preprocessor = new PreprocessorOptions
        {
            LanguageVersion = LanguageVersion.V1364_2005,
            InitialKeywordVersion = KeywordVersion.V1364_2001,
        },
    };
    var t2001 = SyntaxTree.FromText("module m(input logic); endmodule", "w299_01.v", v2001Opts);
    AssertTrue(t2001.Diagnostics.Count == 0, "expected 'logic' as identifier under 1364-2001 keywords");

    var v2005Opts = new ParseOptions
    {
        LanguageVersion = LanguageVersion.V1364_2005,
        Preprocessor = new PreprocessorOptions
        {
            LanguageVersion = LanguageVersion.V1364_2005,
            InitialKeywordVersion = KeywordVersion.V1364_2005,
        },
    };
    var t2005 = SyntaxTree.FromText("module m(input logic); endmodule", "w299_05.v", v2005Opts);
    AssertTrue(t2005.Diagnostics.Count == 0, "expected 'logic' as identifier under 1364-2005 keywords");

    var sv2005Opts = new ParseOptions
    {
        LanguageVersion = LanguageVersion.V1800_2017,
        Preprocessor = new PreprocessorOptions
        {
            LanguageVersion = LanguageVersion.V1800_2017,
            InitialKeywordVersion = KeywordVersion.V1800_2005,
        },
    };
    var tSv2005 = LexText("logic", new LexerOptions { LanguageVersion = sv2005Opts.LanguageVersion });
    AssertTrue(tSv2005.Tokens.Any(t => t.Kind == TokenKind.LogicKeyword) &&
               LexerFacts.LookupKeyword("logic", KeywordVersion.V1800_2005) == TokenKind.LogicKeyword &&
               LexerFacts.LookupKeyword("logic", KeywordVersion.V1364_2005) is null,
        "expected 'logic' to be a keyword in 1800-2005+ and an identifier in 1364-2005");
});

// Runs body on a thread with a 1 MB stack, less than any real caller has, so these
// tests fail if the front end goes back to relying on the caller's stack.
static void OnSmallStack(Action body)
{
    Exception? failure = null;
    var thread = new Thread(() => { try { body(); } catch (Exception ex) { failure = ex; } }, 1 << 20);
    thread.Start();
    thread.Join();
    if (failure is not null) throw new Exception(failure.Message, failure);
}

RunTest("long_and_nested_source_elaborates_on_small_stack", () => OnSmallStack(() =>
{
    static string Repeat(string s, int n) => new StringBuilder(s.Length * n).Insert(0, s, n).ToString();
    (string Name, string Body)[] cases =
    [
        ("operator chain", "assign y = a" + Repeat(" | a", 4000) + ";"),
        ("parentheses", "assign y = " + Repeat("(", 900) + "a" + Repeat(")", 900) + ";"),
        ("ternary chain", "assign y = " + Repeat("a ? 1'b1 : ", 900) + "1'b0;"),
        ("else-if chain", "always_comb " + Repeat("if (a) y = 1; else ", 900) + "y = 0;"),
        ("nested blocks", "initial " + Repeat("begin ", 900) + "y = 1; " + Repeat("end ", 900)),
        ("event list", "always @(a" + Repeat(" or a", 4000) + ") y = 1;"),
    ];
    foreach (var (name, body) in cases)
    {
        var tree = SyntaxTree.FromText($"module t(input logic a, output logic y); {body} endmodule", "deep.sv");
        AssertTrue(!tree.Diagnostics.HasErrors, $"{name}: {tree.FormatDiagnostics()}");
        var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "t" });
        AssertTrue(res.TryGetValue(out var db, out var err), $"{name}: {err?.Message}");
        AssertTrue(UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ModuleInst).Count > 0, name);
        AssertTrue(tree.ToSourceString().Length > body.Length, $"{name}: source round trip");
    }
}));

RunTest("nesting_past_the_limit_reports_one_error", () => OnSmallStack(() =>
{
    static string Repeat(string s, int n) => new StringBuilder(s.Length * n).Insert(0, s, n).ToString();
    const int n = 20_000;
    (string Name, string Source)[] cases =
    [
        ("operator chain", "module t; assign y = a" + Repeat("|a", n) + "; endmodule"),
        ("parentheses", "module t; assign y = " + Repeat("(", n) + "a" + Repeat(")", n) + "; endmodule"),
        ("nested blocks", "module t; initial " + Repeat("begin ", n) + Repeat("end ", n) + "endmodule"),
        ("generate blocks", "module t; " + Repeat("if (1) begin ", n) + Repeat("end ", n) + "endmodule"),
        ("structs", "module t; " + Repeat("struct packed { ", n) + "logic f; " + Repeat("} f; ", n) + "endmodule"),
        ("constraints", "class c; constraint k { " + Repeat("if (x) { ", n) + "x > 1; " + Repeat("} ", n) + "} endclass"),
        ("sequences", "module t; assert property (@(posedge a) " + Repeat("(a ##1 ", 3000) + "a" + Repeat(")", 3000) + "); endmodule"),
        ("properties", "module t; assert property (@(posedge a) " + Repeat("not ", n) + "a); endmodule"),
        ("event parentheses", "module t; always @" + Repeat("(", n) + "posedge a" + Repeat(")", n) + " y = 1; endmodule"),
        ("scoped name", "module t; initial y = a" + Repeat("::a", n) + "; endmodule"),
        ("ifdef parentheses", "`ifdef " + Repeat("(", n) + "A" + Repeat(")", n) + "\n`endif\nmodule t; endmodule"),
        ("ifdef chain", "`ifdef A" + Repeat("||A", n) + "\n`endif\nmodule t; endmodule"),
    ];
    foreach (var (name, source) in cases)
    {
        var tree = SyntaxTree.FromText(source, "too_deep.sv");
        AssertEq(tree.Diagnostics.Items.Count(d => d.Code == DiagCode.ParseTreeTooDeep), 1, $"{name}: one depth error");
        AssertEq(tree.Diagnostics.Items.Count(d => d.Code.DefaultSeverity == DiagnosticSeverity.Error), 1, $"{name}: no follow-on errors");
        // The CLI elaborates after parse errors too, so a cut-off tree must stay safe to walk.
        _ = UhdmElaborator.Elaborate(tree);
    }
}));

RunTest("diagnostics_for_very_long_lines_stay_bounded", () =>
{
    string source = "module t; " + new StringBuilder().Insert(0, ") ", 20_000) + "endmodule\n";
    var tree = SyntaxTree.FromText(source, "junk.sv");
    AssertTrue(tree.Diagnostics.Items.Count > 1000, "expected many errors");
    AssertTrue(tree.FormatDiagnostics().Length < 32 << 20, "formatted diagnostics must stay bounded");
});

RunTest("config_design_with_bad_cell_terminates", () =>
{
    foreach (var cell in new[] { "123", "work.", "work.123", "(", "a 5 b" })
    {
        var tree = SyntaxTree.FromText($"config c; design {cell}; endconfig module t; endmodule", "config_bad.sv");
        AssertTrue(tree.Diagnostics.HasErrors, $"design {cell} must be rejected");
        AssertTrue(((CompilationUnitSyntax)tree.Root).Members.Items.Any(m => m is ModuleDeclarationSyntax), $"design {cell}: parser must recover");
    }
    var good = SyntaxTree.FromText("config c; design work.t u; endconfig module t; endmodule", "config_ok.sv");
    AssertTrue(!good.Diagnostics.HasErrors, good.FormatDiagnostics());
});

RunTest("end_label_on_unnamed_block_is_an_error", () =>
{
    foreach (var body in new[] { "begin end : foo", "fork join : foo", "fork join_none : foo" })
    {
        var res = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; initial {body} endmodule", "end_label.sv"));
        AssertTrue(res.Errors.Count == 1 && res.Errors[0].StartsWith("VFE_END_LABEL_WITHOUT_NAME end_label.sv:1 "), $"{body}: {string.Join("; ", res.Errors)}");
    }
    var ok = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; initial begin : a end : a initial fork : b join : b endmodule", "end_label.sv"));
    AssertTrue(ok.Ok, string.Join("; ", ok.Errors));
});

RunTest("class_without_a_name_is_an_error", () =>
{
    foreach (var src in new[]
    {
        "typedef enum int {Z = class} E; class Foo; int b; endclass module t; endmodule",
        "module t; class ; int b; endclass endmodule",
        "class Outer; class ; int b; endclass endclass module t; endmodule",
    })
    {
        var tree = SyntaxTree.FromText(src, "unnamed_class.sv");
        AssertTrue(tree.Diagnostics.HasErrors, "parser must reject the source");
        var res = UhdmElaborator.Elaborate(tree);
        AssertTrue(res.Errors.Any(e => e.StartsWith("VFE_UNNAMED_CLASS unnamed_class.sv:1 ")), $"{src}: {string.Join("; ", res.Errors)}");
    }
});

RunTest("self_instantiation_stops_at_the_depth_limit", () =>
{
    foreach (var body in new[] { "m a(); m b();", "m a[3:0]();", "n a(); n b(); endmodule module n; m c(); m d();" })
    {
        var res = UhdmElaborator.Elaborate([SyntaxTree.FromText($"module m; {body} endmodule module t; m x(); endmodule", "self.sv")],
            new ElaborationOptions { TopModule = "t" });
        AssertEq(res.Errors.Count(e => e.StartsWith("module instantiation depth exceeded")), 1, body);
    }
    // Recursion that a parameter ends is legal and must still build every instance.
    var ok = UhdmElaborator.ElaborateResult([SyntaxTree.FromText("""
        module m #(parameter N = 4);
          if (N > 0) begin : g m #(N-1) a(); m #(N-1) b(); end
        endmodule
        module t; m #(3) x(); endmodule
        """, "recursive.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(ok.TryGetValue(out var db, out var err), err?.Message ?? "recursive");
    AssertEq(UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ModuleInst).Count(i => i.GetFieldString("VpiDefName") == "work@m"), 15);
});

RunTest("constant_functions_have_bounded_work", () =>
{
    static IReadOnlyList<string> Errors(string decls, string value, string type = "string") =>
        UhdmElaborator.Elaborate([SyntaxTree.FromText($"module t; {decls} localparam {type} V = {value}; endmodule", "bounded.sv")],
            new ElaborationOptions { TopModule = "t" }).Errors;

    AssertTrue(Errors("""function automatic string f(); int a; f = "x"; for (a = 0; a < 40; a++) f = {f, f}; endfunction""", "f()").Count > 0,
        "a string that doubles 40 times must be rejected");
    AssertTrue(Errors("""function automatic string f(); int a; f = "x"; for (a = 0; a < 3; a = a) f = {f, "abcdefgh"}; endfunction""", "f()").Count > 0,
        "a string that grows forever must be rejected");
    var ok = Errors("""function automatic string f(); int a; f = "x"; for (a = 0; a < 12; a++) f = {f, f}; endfunction""", "f()");
    AssertTrue(ok.Count == 0, string.Join("; ", ok));
});

RunTest("wave300_m10_consolidation_lock", () =>
{
    AssertTrue(LexerFacts.ParseLanguageSpec("1364-1995") is not null &&
               LexerFacts.ParseLanguageSpec("1800-2023") is not null,
        "expected Wave 299 language specs available in consolidation");

    const string src = """
        typedef int u_int_t;
        class u_cls;
          static int k = 5;
        endclass
        package p;
          int pk = u_cls::k;
          int pw = $bits(u_int_t);
        endpackage
        interface bus_if #(parameter int W = 8);
          logic d;
          localparam int W2 = W * 2;
          modport mp(output d);
        endinterface
        class c_ref;
          static function int get(); return 42; endfunction
        endclass
        class c_holder;
          int val = c_ref::get();
          function void c_ref(); endfunction
        endclass
        module leaf(input logic clk, bus_if.mp b[1:0], output wire tie = 1'b1);
          localparam int BW = b[0].W2;
          int q[$:5];
          real r = real'(3.5);
          c_holder h;
          int sum;
          always_ff @(posedge clk) sum <= p::pk + p::pw + BW + int'(r);
        endmodule
        module top(input logic clk);
          bus_if #(.W(4)) ba[1:0] ();
          wire t;
          leaf u(.clk(clk), .b(ba), .tie(t));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "w300.sv")],
        new ElaborationOptions { TopModule = "top" });
    AssertTrue(res.TryGetValue(out var design, out var err) && design is not null,
        err?.Message ?? "expected Wave 300 consolidated design to elaborate cleanly");
    var rt = UhdmDatabase.Load(design!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.ClassDefn).Count >= 3 &&
               rt.GetFactory(UhdmObjectType.ContAssign).Count >= 1 &&
               rt.GetFactory(UhdmObjectType.Design).Single().GetFieldList("AllPackages").Any(x => x.Name == "p"),
        "expected Wave 300 consolidated UHDM graph to retain classes, ANSI tie ContAssign, and package p");
});

RunTest("void_function_returns_elaborate_in_every_scope", () =>
{
    // Module, package, class, extern, pure virtual and interface-class
    // prototypes all reach the shared return-variable path.
    const string src = """
        package p;
          function automatic void pkg_f(); endfunction
        endpackage
        interface class ic;
          pure virtual function void ic_f();
        endclass
        virtual class base;
          pure virtual function void pure_f();
        endclass
        class c extends base implements ic;
          virtual function void ic_f(); endfunction
          virtual function void pure_f(); endfunction
          extern function void ext_f();
          static function void st_f(); endfunction
        endclass
        function void c::ext_f(); endfunction
        module t;
          function automatic void mod_f(input int n); endfunction
          initial begin
            c h = new;
            mod_f(1); p::pkg_f(); h.ic_f(); h.pure_f(); h.ext_f(); c::st_f();
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "void_fn.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "void_fn");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var funcs = rt.GetFactory(UhdmObjectType.Function).ToList();
    foreach (var name in new[] { "pkg_f", "ic_f", "pure_f", "ext_f", "st_f", "mod_f" })
    {
        var matches = funcs.Where(f => f.Name == name).ToList();
        AssertTrue(matches.Count > 0, $"missing function {name}");
        AssertTrue(matches.All(f => f.GetFieldRef("Return")?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.ObjectType
            == UhdmObjectType.VoidTypespec), $"{name} must keep a void return typespec");
    }
});

RunTest("packed_level_select_keeps_sign_in_packed_graph", () =>
{
    const string src = """
        module t;
          typedef logic signed [3:0] nib_t;
          typedef nib_t [1:0] pair_t;
          typedef struct packed { pair_t p; } s_t;
          s_t s; int i; int r;
          initial begin r = s.p[1]; r = s.p[i]; end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "packed_level.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "packed_level");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    foreach (var kind in new[] { UhdmObjectType.PartSelect, UhdmObjectType.IndexedPartSelect })
    {
        var sel = rt.GetFactory(kind).FirstOrDefault(n => n.GetFieldBool("VpiStructMember"));
        AssertTrue(sel is not null, $"expected a member {kind}");
        AssertTrue(sel!.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldBool("VpiSigned") == true, $"{kind} must keep a signed typespec");
    }
});

RunTest("virtual_interface_prototype_keeps_nested_interface", () =>
{
    const string src = """
        interface inner_if; int v; endinterface
        interface outer_if; inner_if a(); endinterface
        class drv; virtual outer_if vif; endclass
        module t; drv d; endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "nested_vif.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "nested_vif");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertTrue(rt.GetFactory(UhdmObjectType.InterfaceInst).Any(i => i.GetFieldList("Interfaces").Any(n => n.Name == "a")), "nested interface 'a'");
});

RunTest("unreferenced_and_referenced_interface_prototypes", () =>
{
    const string src = """
        interface QBus (input logic k); logic data; logic [7:0] arr[0:1]; endinterface
        interface Unused; logic data; endinterface
        class drv; virtual QBus vif; endclass
        module t; drv d; endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "vif_proto.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "vif_proto");
    var protos = UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Design).Single().GetFieldList("AllInterfaces");
    AssertTrue(protos.Single(i => i.Name == "QBus").GetFieldList("Variables").Any(a => a.Name == "arr"), "QBus prototype keeps array 'arr'");
    AssertTrue(protos.All(i => i.Name != "Unused"), "no prototype for an unused interface");
});

RunTest("array_initializers_in_generate_and_constant_patterns", () =>
{
    const string src = """
        module t;
          localparam int P = 7;
          for (genvar i = 1; i < 2; i++) begin : g
            int a[3] = '{10, i + 1, P};
            int d[2][2] = '{default: 4};
            int r[4] = '{2{5, 6}};
            int q[$] = '{8, 9};
          end
          int m[2] = '{P, P * 2};
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "gen_init.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "gen_init");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    string Init(string name) => string.Join(",", rt.GetFactory(UhdmObjectType.ArrayVar).Single(v => v.Name == name)
        .GetFieldRef("Expr")!.GetFieldList("Operands").Select(o => o.GetFieldString("VpiValue").Split(':')[1]));
    AssertEq(Init("a"), "10,2,7");
    AssertEq(Init("d"), "4,4,4,4");
    AssertEq(Init("r"), "5,6,5,6");
    AssertEq(Init("q"), "8,9");
    AssertEq(Init("m"), "7,14");
});

RunTest("dpi_open_array_formals_named_on_function", () =>
{
    const string src = """
        module t;
          import "DPI-C" function void f(input int d1[], input int plain, input int d2[][]);
          if (1) begin : g
            import "DPI-C" function void h(input int d1[]);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "dpi_open.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "dpi_open");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    string Open(string name) => string.Join(",", rt.GetFactory(UhdmObjectType.Function).Single(n => n.Name == name)
        .GetFieldList("Attributes").Where(a => a.Name == "vfe.dpi_open_array.1").Select(a => a.GetFieldString("VpiValue")));
    AssertEq(Open("f"), "d1:1,d2:2");
    AssertEq(Open("h"), "d1:1");
});

RunTest("dpi_formals_resolve_named_types", () =>
{
    // Subroutines are collected before typedefs and parameters are elaborated.
    const string src = """
        package p;
          typedef struct packed { byte hi; byte lo; } pair_t;
          typedef logic [69:0] wide_t;
          import "DPI-C" function chandle p_imp(input pair_t s, output wide_t w);
          class user;
            int got;
            function new(int v); got = twice(v); endfunction
          endclass
          function automatic int twice(int v); return v * 2; endfunction
        endpackage
        module leaf #(parameter int N = 3);
          typedef bit [15:0] half_t;
          import "DPI-C" function void m_imp(input half_t v[N]);
        endmodule
        module t;
          import p::*;
          leaf #(.N(5)) x();
          user u;
          initial u = new(4);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "dpi_named.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "dpi_named");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    UhdmNode[] Formals(string name) => rt.GetFactory(UhdmObjectType.Function).First(n => n.Name == name).GetFieldList("Io_decls").ToArray();
    var imp = Formals("p_imp");
    AssertEq(string.Join(",", imp.Select(f => f.GetFieldInt("VpiSize"))), "16,70");
    AssertEq(Formals("m_imp").Length, 1);
    var type = Formals("m_imp")[0].GetFieldRef("Typespec");
    if (type?.ObjectType == UhdmObjectType.RefTypespec) type = type.GetFieldRef("Actual_typespec");
    AssertEq(type!.ObjectType, UhdmObjectType.ArrayTypespec);
});

RunTest("dpi_system_style_names_call_the_import", () =>
{
    const string src = """
        import "DPI-C" c_task = function void \$c_task (int i);
        import "DPI-C" c_func = function int \$c_func (int i);
        module t;
          int r;
          initial begin $c_task(1); r = $c_func(2); end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "dpi_dollar.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "dpi_dollar");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    AssertEq(rt.GetFactory(UhdmObjectType.FuncCall).Count(n => n.Name is "$c_task" or "$c_func"), 2);
    AssertEq(rt.GetFactory(UhdmObjectType.SysFuncCall).Count(n => n.Name.StartsWith("$c_")), 0);
});

RunTest("string_params_fold_typename_and_pattern_format", () =>
{
    const string src = """
        module t;
          int aa[string];
          localparam string TN = $typename(aa);
          typedef struct { int f, s; } s_t;
          parameter s_t S = '{f: 10, s: 20};
          parameter string SS = $sformatf(">%p<", S);
          initial $display(TN, SS);
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "text_param.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "text_param");
    var rt = UhdmDatabase.Load(db!.ToPackedBytes());
    var texts = rt.GetFactory(UhdmObjectType.Constant).Select(c => c.GetFieldString("VpiValue")).ToList();
    AssertTrue(texts.Any(v => v.Contains("[string]", StringComparison.Ordinal)), "folded $typename text");
    AssertTrue(texts.Any(v => v.Contains("'{f:10, s:20}", StringComparison.Ordinal)), "folded %p text");
});

static (Dictionary<string, string> Params, string Errors) ElabParams(string src, string file)
{
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, file)], new ElaborationOptions { TopModule = "t" });
    if (!res.TryGetValue(out var db, out var err)) return ([], err?.Message ?? "failed");
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var p in UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Parameter))
        values[p.Name] = $"{p.GetFieldString("VpiValue")}/{p.GetFieldInt("VpiSize")}";
    return (values, string.Empty);
}

static void AssertParams(string src, string file, params (string Name, string Value)[] expected)
{
    var (values, errors) = ElabParams(src, file);
    AssertEq(errors, string.Empty);
    foreach (var (name, value) in expected) AssertEq(values.GetValueOrDefault(name), value, $"{name}: expected {value}, got {values.GetValueOrDefault(name)}");
}

// Expected values were checked with slang 12.2 and Verilator.
RunTest("constant_expression_uses_assignment_context", () => AssertParams("""
    module t;
      localparam logic [7:0] S = 200;
      localparam logic [39:0] A = 195 << 35;
      localparam int C = S + S;
      localparam logic signed [7:0] N = -8'sd100;
      localparam int CC = N + N;
      localparam logic [15:0] M1 = {1'b1 ? 4'hf : 8'h1, 1'b1} + S;
      localparam logic [99:0] D = 100'hfffffffffffffffffffffffff / 100'd3;
      localparam int F = 32'd4294967295 % 7;
      localparam int IN = 3 inside {[1:4], 9};
      localparam int CB = $countbits(8'b0001_0110, '1);
    endmodule
    """, "const_context.sv",
    ("A", "HEX:1800000000/40"), ("C", "INT:400/32"), ("CC", "INT:-200/32"), ("M1", "HEX:e7/16"),
    ("D", "HEX:5555555555555555555555555/100"), ("F", "INT:3/32"), ("IN", "INT:1/32"), ("CB", "INT:3/32")));

RunTest("packed_assignment_pattern_parameters", () => AssertParams("""
    package pk;
      typedef enum logic [1:0] { DIS, PAR, MRG } u_t;
      typedef u_t [0:2] f_t;
      typedef logic [3:0][7:0] b4_t;
    endpackage
    module sub #(parameter pk::b4_t OVR = '{default: 0}, parameter logic [7:0] BITS = 0)(); endmodule
    module t;
      parameter pk::f_t IDX = '{default: pk::PAR, 1: pk::MRG};
      parameter pk::f_t POS = '{pk::PAR, pk::DIS, pk::MRG};
      localparam logic [3:0][7:0] KEY = '{1: 8'd20, 3: 8'd40, default: 8'd99};
      localparam logic [1:0][1:0][3:0] NEST = '{'{1, 2}, '{default: 7}};
      localparam logic [3:0][3:0] REP = '{2{1, 2}};
      localparam int TYPED = int'{default: 1};
      typedef struct packed { logic [1:0] addr; logic sel; logic [2:0] z; } rec_t;
      localparam rec_t REC = '{addr: '{default: '1}, sel: 1'b0, z: '{1, 0, 1}};
      sub #(.OVR('{1, 2, 3, 4}), .BITS('{default: 1})) s();
    endmodule
    """, "packed_pattern_param.sv",
    ("IDX", "HEX:19/6"), ("POS", "HEX:12/6"), ("KEY", "HEX:28631463/32"), ("NEST", "HEX:1277/16"),
    ("REP", "HEX:1212/16"), ("TYPED", "INT:-1/32"), ("REC", "HEX:35/6"), ("OVR", "HEX:1020304/32"), ("BITS", "HEX:ff/8")));

RunTest("constant_operands_keep_their_syntax_and_scope", () => AssertParams("""
    parameter int SHARED = 42;
    module t;
      localparam int SHARED = 19;
      localparam int OUTER = $unit::SHARED;
      typedef enum int { FOO = 2, BAR = 6, BAZ } e_t;
      localparam e_t CUR = BAR;
      localparam e_t LOW = CUR.first;
      localparam e_t HIGH = CUR.last();
      localparam CAT = $unsigned(({8'h12, 8'h34}));
      localparam PAR = $unsigned((^{8'h12, 8'h34}));
    endmodule
    """, "const_operands.sv",
    ("OUTER", "INT:42/32"), ("LOW", "INT:2/32"), ("HIGH", "INT:7/32"), ("CAT", "HEX:1234/16"), ("PAR", "HEX:1/1")));

RunTest("dynamic_constant_table_reads_share_one_array", () =>
{
    const string src = """
        module t;
          localparam int A[64] = '{0: -1, 63: 23, default: 7};
          int i;
          initial $display("%0d %0d %0d", A[i], A[i+1], A[63]);
        endmodule
        """;
    var result = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "lookup.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(result.TryGetValue(out var db, out var err), err?.Message ?? "lookup");
    var graph = UhdmDatabase.Load(db!.ToPackedBytes());
    var table = graph.GetFactory(UhdmObjectType.ArrayVar).Single(a => a.Name == "A");
    AssertTrue(table.GetFieldBool("VpiConstantVariable"), "mutable lookup table");
    var args = graph.GetFactory(UhdmObjectType.SysTaskCall).Single().GetFieldList("Tf_call_args");
    foreach (var arg in args.Skip(1).Take(2))
        AssertTrue(arg.ObjectType == UhdmObjectType.BitSelect && ReferenceEquals(table, arg.GetFieldRef("Actual_group")),
            "expected a direct read of the shared table");
    AssertEq(args[3].ObjectType, UhdmObjectType.Constant);
});

RunTest("multidimensional_constant_tables_share_storage_and_keep_each_index", () =>
{
    const string src = """
        module t;
          typedef struct { bit [3:0] hi; bit [3:0] lo; } pair_t;
          localparam pair_t M[2][2] = '{'{'{1,2},'{3,4}},'{'{5,6},'{7,8}}};
          localparam int N[3:2][-1:1][2] = '{default: '{default: '{9,10}}};
          int i, j;
          initial $display("%p %p %p %0d %0d", M[i][j], M[0][j], M[1][1], N[i][j][1], N[2][0][j]);
        endmodule
        """;
    var result = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "matrix.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(result.TryGetValue(out var db, out var err), err?.Message ?? "matrix");
    var graph = UhdmDatabase.Load(db!.ToPackedBytes());
    var args = graph.GetFactory(UhdmObjectType.SysTaskCall).Single().GetFieldList("Tf_call_args");
    foreach (var (name, rank, start) in new[] { ("M", 2, 1), ("N", 3, 4) })
    {
        var table = graph.GetFactory(UhdmObjectType.ArrayVar).Single(a => a.Name == name);
        AssertTrue(table.GetFieldBool("VpiConstantVariable"), name);
        foreach (var read in args.Skip(start).Take(2))
        {
            AssertTrue(read.ObjectType == UhdmObjectType.BitSelect && ReferenceEquals(table, read.GetFieldRef("Actual_group")),
                $"expected direct read of {name}");
            var index = read.GetFieldRef("VpiIndex")!;
            AssertEq(index.GetFieldString("VpiDecompile"), "vfe.md_index");
            AssertEq(index.GetFieldList("Operands").Count, rank);
        }
    }
    AssertEq(args[3].ObjectType, UhdmObjectType.Constant);
    foreach (var arg in args.Skip(1).Take(3))
        AssertTrue(arg.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.ObjectType == UhdmObjectType.StructTypespec,
            "lost pair_t");
});

RunTest("constant_record_elements_keep_their_type_for_display", () =>
{
    const string src = """
        package p;
          typedef struct { bit [3:0] hi; bit [3:0] lo; } pair_t;
          localparam pair_t A[2] = '{'{1,2}, '{3,4}};
        endpackage
        module t;
          localparam p::pair_t B[2] = '{'{5,6}, '{7,8}};
          int i = 1;
          initial $display("%p %p %p %p %p %p %p %p", B[0], B[i], p::A[0], p::A[i],
                           i ? B[1] : B[0], i ? p::A[1] : p::A[0],
                           i ? (i ? B[i] : B[0]) : B[1], 1 ? B[0] : B[1]);
        endmodule
        """;
    var result = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "pairs.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(result.TryGetValue(out var db, out var err), err?.Message ?? "pairs");
    var args = UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.SysTaskCall).Single().GetFieldList("Tf_call_args");
    AssertEq(args.Count, 9);
    AssertEq(args[2].ObjectType, UhdmObjectType.BitSelect);
    AssertEq(args[4].ObjectType, UhdmObjectType.BitSelect);
    var record = args[1].GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
    AssertTrue(record?.ObjectType == UhdmObjectType.StructTypespec, "missing pair_t");
    foreach (var arg in args.Skip(1))
        AssertTrue(ReferenceEquals(record, arg.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")),
            $"lost pair_t on {arg.ObjectType}");
});

RunTest("real_function_call_keeps_its_type", () =>
{
    const string src = """
        module t;
          function real fr(real x); return x; endfunction
          initial $display("%0.1f", fr(3));
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "real_call.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "real_call");
    var call = UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.SysTaskCall).Single().GetFieldList("Tf_call_args")[1];
    AssertEq(call.ObjectType, UhdmObjectType.FuncCall);
});

RunTest("unresolved_values_are_errors_not_zero", () =>
{
    void Rejects(string body, string code)
    {
        var (_, errors) = ElabParams($"module sub #(parameter int V = 5)(); endmodule\nmodule t; {body} endmodule", "unresolved.sv");
        AssertTrue(errors.Contains(code, StringComparison.Ordinal), $"{body}: expected {code}, got '{errors}'");
        AssertTrue(errors.Contains("unresolved.sv:2", StringComparison.Ordinal), $"{body}: expected a source line, got '{errors}'");
    }
    Rejects("int v; localparam int P = v;", "VFE_UNRESOLVED_PARAMETER");
    Rejects("int v; sub #(.V(v)) s();", "VFE_UNRESOLVED_PARAMETER");
    Rejects("typedef union tagged { void A; int B; } u_t; initial $display(\"%p\", tagged B 3);", "VFE_UNSUPPORTED_EXPR");
    Rejects("typedef union tagged { void A; int B; } u_t; u_t u; initial if (u matches tagged C .n) $finish;", "VFE_UNSUPPORTED_PATTERN");
    Rejects("typedef struct { int m[2][3]; } r_t; r_t r; initial r.m[2][0] = 1;", "VFE_RECORD_ARRAY");
});

RunTest("if_condition_accepts_implication_and_equivalence", () =>
{
    const string src = """
        module t;
          logic a, b, c; int n;
          always_comb begin
            if (a -> b) n = 1; else if (a <-> b) n = 2;
            if (a &&& b &&& c) n = 3;
          end
        endmodule
        """;
    var tree = SyntaxTree.FromText(src, "if_implies.sv");
    var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "if_implies");
    var ops = UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Operation).Select(o => o.GetFieldInt("VpiOpType")).ToList();
    AssertEq(ops.Count(o => o == UhdmVpi.VpiLogAndOp), 2);
    AssertEq(ops.Count(o => o != UhdmVpi.VpiLogAndOp), 2);
});

static UhdmDatabase ElabOk(string src, string file)
{
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, file)], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? file);
    return UhdmDatabase.Load(db!.ToPackedBytes());
}

static string CastWidths(UhdmNode concat) => string.Join(",", concat.GetFieldList("Operands").Select(o => o.GetFieldInt("VpiSize")));

// The names and values below were simulated end to end with VeloSim.
RunTest("tagged_unions_lower_to_tag_and_members", () =>
{
    var rt = ElabOk("""
        module t;
          typedef union tagged { void None; int Num; struct { logic [3:0] x, y; } Pos; } u_t;
          typedef union tagged packed { void None; bit [7:0] B; bit [15:0] W; } p_t;
          u_t u; p_t p; int r;
          initial begin
            u = tagged Num 5;
            u = tagged None;
            p = tagged W 16'h1234;
            if (u matches tagged Pos '{.x, .y} &&& x < y) r = x; else r = 1;
            case (u) matches
              tagged Num .n &&& n > 3: r = n;
              tagged None: r = 2;
              default: r = 3;
            endcase
            r = u matches tagged Num .n ? n : 0;
          end
        endmodule
        """, "tagged.sv");
    var tagged = rt.GetFactory(UhdmObjectType.StructTypespec).First(s => s.GetFieldList("Members").Any(m => m.Name == "__vfe_tag"));
    AssertEq(string.Join(",", tagged.GetFieldList("Members").Select(m => m.Name)), "__vfe_tag,Num,Pos");
    var packed = rt.GetFactory(UhdmObjectType.UnionTypespec).First(s => s.GetFieldBool("VpiTagged"));
    AssertEq(string.Join(",", packed.GetFieldList("Members").Select(m => m.Name)), "B,W,__vfe_all");
    var all = packed.GetFieldList("Members")[2].GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
    AssertEq(all.GetFieldList("Ranges")[0].GetFieldRef("Left_expr")!.GetFieldString("VpiValue").Split(':')[1], "17");
    // Two matches need a flag: one has a guard and an else, the other a guarded item.
    AssertEq(rt.GetFactory(UhdmObjectType.BitVar).Count(v => v.Name == "__vfe_hit"), 2);
});

RunTest("struct_patterns_size_each_member", () =>
{
    var rt = ElabOk("""
        module t;
          typedef struct { bit [4:0] a; byte b; } in_t;
          typedef struct { in_t s; logic [39:0] w; byte v[2]; } out_t;
          out_t o; in_t arr[2]; int x, y;
          function automatic void f(in_t i); endfunction
          function automatic in_t g(int p); return '{b: p, a: 1}; endfunction
          initial begin
            o.s = '{b: x, a: y};
            arr[1] = '{b: x, a: y};
            f('{b: x, a: y});
            o = '{w: x, s: '{b: x, a: y}, v: '{default: y}};
          end
        endmodule
        """, "record_pattern.sv");
    var concats = rt.GetFactory(UhdmObjectType.Operation).Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiConcatOp).ToList();
    AssertEq(concats.Count(c => CastWidths(c) == "5,8"), 4);
    AssertEq(concats.Count(c => CastWidths(c) == "5,8,40,8,8"), 1);
    foreach (var c in concats.Where(c => CastWidths(c) == "5,8" && c.GetFieldList("Operands")[0].ObjectType == UhdmObjectType.Operation))
        AssertEq(c.GetFieldList("Operands")[0].GetFieldList("Operands")[0].Name, "y");
});

RunTest("struct_member_matrix_selects_whole_elements", () =>
{
    var rt = ElabOk("""
        module t;
          typedef struct { int k; byte m[2][3]; } r_t;
          r_t r; int x;
          initial x = r.m[1][0];
        endmodule
        """, "record_matrix.sv");
    AssertEq(rt.GetFactory(UhdmObjectType.BitSelect).Count, 0);
    var element = rt.GetFactory(UhdmObjectType.PartSelect).Single(p => p.GetFieldBool("VpiStructMember"));
    string Bound(string name) => element.GetFieldRef(name)!.GetFieldString("VpiValue").Split(':')[1];
    AssertEq(Bound("Left_range") + ":" + Bound("Right_range"), "23:16");
    AssertTrue(element.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldBool("VpiSigned"), "a byte element is signed");
});

RunTest("procedural_assign_overrides_like_force", () =>
{
    var plain = ElabOk("module t; logic [3:0] r, a, b; initial begin assign r = a; deassign r; assign {a, b} = 1; deassign {a, b}; end endmodule", "proc_assign.sv");
    AssertEq(plain.GetFactory(UhdmObjectType.Force).Count, 2);
    AssertEq(plain.GetFactory(UhdmObjectType.Release).Count, 2);

    // With both on one variable, a release falls back to the assignment.
    var both = ElabOk("module t; logic [3:0] r, a; initial begin assign r = a; force r = 3; release r; deassign r; end endmodule", "proc_both.sv");
    AssertEq(string.Join(",", both.GetFactory(UhdmObjectType.Force).Select(f => $"{f.GetFieldRef("Lhs")!.Name}={f.GetFieldRef("Rhs")!.Name}").Order(StringComparer.Ordinal)),
        "__vfe_assign_r=a,r=,r=__vfe_assign_r,r=__vfe_assign_r");
    AssertEq(both.GetFactory(UhdmObjectType.LogicVar).Single(v => v.Name == "__vfe_assign_r").GetFieldInt("VpiSize"), 4);

    // A force the shadow cannot see is an error, not a wrong value.
    var (_, errors) = ElabParams("module s; logic r; initial assign r = 1; endmodule\nmodule t; s u(); initial force u.r = 0; endmodule", "proc_path.sv");
    AssertTrue(errors.Contains("VFE_UNSUPPORTED_PROCEDURAL_ASSIGN", StringComparison.Ordinal), $"expected an error, got '{errors}'");
});

RunTest("external_methods_match_by_type_and_name", () =>
{
    var rt = ElabOk("""
        package p; function automatic int twice(int v); return v * 2; endfunction endpackage
        class B; virtual function int id(); return 1; endfunction endclass
        class A extends B;
          typedef int my_t;
          extern function new(int x = 7, int y = 2);
          extern virtual function int id();
          extern local static function int stat(int a);
          extern function int both(input int a, output int b);
          extern function my_t alias_type(my_t z);
          extern function automatic int omitted(int q = 9);
          function int doubled(int v); return p::twice(v); endfunction
        endclass
        function A::new(int x = 7, int y = 2); endfunction
        function int A::id(); return 2; endfunction
        function int A::stat(int a); return a; endfunction
        function int A::both(input int a, output int b); b = a; return a; endfunction
        function A::my_t A::alias_type(my_t z); return z; endfunction
        function automatic int A::omitted(int q); return q; endfunction
        module t; A a; initial a = new; endmodule
        """, "extern.sv");
    var methods = rt.GetFactory(UhdmObjectType.ClassDefn).Single(c => c.Name == "A").GetFieldList("Task_funcs");
    foreach (string name in new[] { "id", "stat", "both", "alias_type", "omitted" })
        AssertTrue(methods.Single(m => m.Name == name).GetFieldRef("Stmt") is not null, $"{name} has its body");

    foreach (string body in new[] { "function byte A::f(int a); return 1; endfunction", "function int A::f(byte a); return 1; endfunction",
        "function int A::f(int b); return 1; endfunction", "function int A::f(int a = 3); return 1; endfunction" })
    {
        var (_, errors) = ElabParams($"class A; extern function int f(int a); endclass\n{body}\nmodule t; A a; endmodule", "extern_bad.sv");
        AssertTrue(errors.Contains("VFE_INVALID_EXTERNAL_METHOD", StringComparison.Ordinal), $"{body}: '{errors}'");
    }
});

RunTest("constructor_arguments_bind_by_name", () =>
{
    var rt = ElabOk("""
        class C; int s; function new(int a = 1, int b = 2, int c = 3); s = a; endfunction endclass
        module t; C o; initial o = new(.c(30), .a(10)); endmodule
        """, "ctor_named.sv");
    var call = rt.GetFactory(UhdmObjectType.FuncCall).Single(c => c.Name == "new");
    AssertEq(string.Join(",", call.GetFieldList("Tf_call_args").Select(a => a.GetFieldString("VpiValue").Split(':')[1])), "10,2,30");
});

RunTest("local_types_and_parameters_in_function_bodies", () =>
{
    var rt = ElabOk("""
        module t;
          function automatic int f(int d);
            typedef struct packed { logic [7:0] r; int i; } e_t;
            localparam e_t T[2] = '{'{r: "1", i: 5}, '{r: "2", i: 6}};
            localparam type b_t = logic [7:0];
            localparam b_t [2:0] P = {"9", "8", "7"};
            localparam b_t C = "x";
            return T[1].i + P[2] + C;
          endfunction
          int x;
          initial begin
            typedef struct packed { logic [3:0] a, b; } p_t;
            localparam p_t Q = '{b: 3, a: 4};
            localparam int R[2] = '{7, 8};
            x = Q.a + R[1] + f(0);
          end
        endmodule
        """, "local_params.sv");
    var values = rt.GetFactory(UhdmObjectType.Constant).Select(c => c.GetFieldString("VpiValue")).ToList();
    // T[1] as a whole, P[2], C, Q.a and R[1].
    foreach (string value in new[] { "HEX:3200000006", "HEX:39", "HEX:78", "HEX:4", "INT:8" })
        AssertTrue(values.Contains(value), $"no constant {value} in {string.Join(" ", values)}");
});

RunTest("keyed_and_named_array_parameters", () =>
{
    var rt = ElabOk("""
        module sub #(parameter type I = logic [4:0], parameter I S[3:0][1:0] = '{default: 1},
                     parameter string N[2] = '{default: "q"}, parameter string M[3] = '{1: "mid", default: "d"})();
          logic [4:0] v; string a, b;
          initial begin v = S[3][1]; a = N[1]; b = M[1]; end
        endmodule
        module t;
          typedef logic [4:0] id_t;
          localparam id_t X[3:0][1:0] = '{default: '{9, 8}};
          sub #(.S(X), .N('{2{"r"}})) u();
        endmodule
        """, "keyed_params.sv");
    var values = rt.GetFactory(UhdmObjectType.Constant).Select(c => c.GetFieldString("VpiValue")).ToList();
    foreach (string text in new[] { "STRING:r", "STRING:mid" }) AssertTrue(values.Contains(text), $"no {text} in {string.Join(" ", values)}");
});

RunTest("interface_ports_on_instance_arrays", () =>
{
    var rt = ElabOk("""
        interface bus(input int p); int data; endinterface
        module sub(input int k, bus b); int got; always_comb got = b.data + k; endmodule
        module t;
          int prim[4]; int ks[2];
          bus i[4](prim[0:3]);
          sub s[2](ks, i[1:2]);
        endmodule
        """, "iface_lanes.sv");
    string Conn(string instance, string port) =>
        rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == instance).GetFieldList("Ports").Single(p => p.Name == port).GetFieldRef("High_conn") is { } high
            ? high.ObjectType == UhdmObjectType.HierPath ? high.GetFieldString("VpiFullName")
                : $"{high.Name}[{high.GetFieldRef("VpiIndex")?.GetFieldString("VpiValue").Split(':')[1]}]" : "open";
    AssertEq(Conn("s[0]", "b.data") + " " + Conn("s[1]", "b.data") + " " + Conn("s[1]", "k"), "i[1].data i[2].data ks[1]");

    var (_, errors) = ElabParams("interface bus; int d; endinterface\nmodule sub(bus b); endmodule\nmodule t; bus i[3](); sub s[2](i); endmodule", "iface_count.sv");
    AssertTrue(errors.Contains("VFE_INTERFACE_SHAPE", StringComparison.Ordinal), $"expected a size error, got '{errors}'");
    (_, errors) = ElabParams("module sub(input int k); endmodule\nmodule t; int a[3]; sub s[3](a[2:0]); endmodule", "slice_order.sv");
    AssertTrue(errors.Contains("VFE_INSTANCE_PORT_WIDTH", StringComparison.Ordinal), $"expected a slice error, got '{errors}'");
});

RunTest("modport_expression_selects_part_of_a_signal", () =>
{
    var rt = ElabOk("""
        interface bus; logic [15:0] a; logic [7:0] b; modport m(input .in(a[11:4]), output .o(b[2])); endinterface
        module sub(bus.m i); assign i.o = i.in[0]; endmodule
        module t; bus x(); sub s(x); endmodule
        """, "modport_part.sv");
    var ports = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name == "s").GetFieldList("Ports");
    AssertEq(string.Join(",", ports.Select(p => $"{p.Name}:{p.GetFieldInt("VpiSize")}")), "i.in:8,i.o:1");
    var (_, errors) = ElabParams("interface bus; logic [7:0] a; modport m(input .in(a[9:2])); endinterface\nmodule sub(bus.m i); endmodule\nmodule t; bus x(); sub s(x); endmodule", "modport_range.sv");
    AssertTrue(errors.Contains("VFE_MODPORT_ALIAS", StringComparison.Ordinal), $"expected a range error, got '{errors}'");
});

RunTest("associative_array_with_two_int_keys", () =>
{
    var rt = ElabOk("module t; logic [7:0] m[int][byte]; int a, b; initial begin m[-1][2] = 5; m[a][b] = 6; end endmodule", "pair_int.sv");
    var keys = rt.GetFactory(UhdmObjectType.BitSelect).Where(s => s.Name == "m").Select(s => s.GetFieldRef("VpiIndex")!).ToList();
    AssertEq(keys.Count, 2);
    AssertEq(keys.Single(k => k.ObjectType == UhdmObjectType.Constant).GetFieldInt("VpiSize"), 40);
    AssertEq(CastWidths(keys.Single(k => k.ObjectType == UhdmObjectType.Operation)), "32,8");
});

RunTest("macro_line_is_the_line_that_uses_the_macro", () =>
{
    AssertParams("`define TWO \\\n  1 + \\\n  `__LINE__\n`define NEST `TWO\nmodule t;\n  localparam int A = `TWO;\n  localparam int B = `NEST;\nlocalparam int C = `__LINE__;\nendmodule",
        "macro_line.sv", ("A", "INT:7/32"), ("B", "INT:8/32"), ("C", "INT:8/32"));
});

RunTest("constant_function_array_locals_keep_initial_values", () =>
{
    AssertParams("""
        module t;
          function automatic int f(int b);
            int a[3] = '{b, b + 1, 7};
            int d[2:0] = '{0: 5, default: b};
            int m[2][2] = '{'{1, 2}, '{3, b}};
            a[0] += 10;
            return a[0] + a[1] + a[2] + d[2] + d[0] * 100 + m[1][1] * 1000 + m[0][1] * 10000;
          endfunction
          localparam int P = f(2);
        endmodule
        """, "const_locals.sv", ("P", "INT:22524/32"));
    var (_, errors) = ElabParams("module t; int x; function automatic int f(); int a[2] = '{x, 1}; return a[0]; endfunction localparam int P = f(); endmodule", "live_local.sv");
    AssertTrue(errors.Contains("VFE_UNRESOLVED_PARAMETER", StringComparison.Ordinal), $"a live initial value was folded: '{errors}'");
});

RunTest("structure_patterns_follow_the_member_order_of_their_target", () =>
{
    var rt = ElabOk("""
        module t;
          typedef struct { byte a; logic [3:0] b; logic [7:0] p; } item_t;
          typedef struct { byte pre; item_t it[2]; } box_t;
          box_t x; item_t q[$];
          function automatic void f(item_t v); endfunction
          initial begin
            x.it[1] = '{p: 1, a: 2, b: 3};
            q.push_back('{p: 1, a: 2, b: 3});
            q = '{'{p: 1, a: 2, b: 3}};
            f('{p: 1, a: 2, b: 3});
          end
        endmodule
        """, "typed_patterns.sv");
    var concats = rt.GetFactory(UhdmObjectType.Operation).Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiConcatOp && o.GetFieldList("Operands").Count == 3).ToList();
    AssertEq(concats.Count, 4);
    foreach (var concat in concats) AssertEq(CastWidths(concat), "8,4,8");
});

RunTest("mixed_structure_pattern_needs_every_member", () =>
{
    var (_, errors) = ElabParams("module t; typedef struct { string s; int n; } r_t; r_t q[$]; initial q.push_back('{n: 1}); endmodule", "missing_member.sv");
    AssertTrue(errors.Contains("VFE_STRUCT_PATTERN", StringComparison.Ordinal), $"expected a missing member error, got '{errors}'");
});

RunTest("foreach_over_a_structure_member_uses_its_bounds", () =>
{
    var rt = ElabOk("module t; typedef struct { byte d[5:3]; } r_t; r_t x; initial foreach (x.d[i]) x.d[i] = 1; endmodule", "member_foreach.sv");
    AssertEq(rt.GetFactory(UhdmObjectType.ForStmt).Single().GetFieldList("VpiForInitStmts").Single().GetFieldRef("Rhs")!.GetFieldString("VpiValue"), "INT:5");
});

RunTest("null_display_argument_is_a_space", () =>
{
    var rt = ElabOk("module t; int a; initial begin $display(a,,a); $display(); end endmodule", "null_argument.sv");
    AssertEq(string.Join(",", rt.GetFactory(UhdmObjectType.SysTaskCall).Select(c => c.GetFieldList("Tf_call_args").Count).Order()), "0,3");
});

RunTest("deep_constant_recursion_is_folded", () =>
{
    const string sum = "function automatic int sum(input int i); if (i == 0) sum = 0; else sum = i + sum(i - 1); endfunction";
    AssertParams($"module t; {sum} localparam int P = sum(1500); endmodule", "deep_recursion.sv", ("P", "INT:1125750/32"));
    var (_, errors) = ElabParams("module t; function automatic int f(int i); return f(i + 1) + f(i + 2); endfunction localparam int P = f(1); endmodule", "endless_recursion.sv");
    AssertTrue(errors.Contains("VFE_UNRESOLVED_PARAMETER", StringComparison.Ordinal), $"endless recursion was folded: '{errors}'");
});

RunTest("packed_array_of_a_two_state_typedef_is_two_state", () =>
{
    var rt = ElabOk("typedef bit node; module t; node [2:0] x; typedef struct { node a, b; } s_t; s_t s; string n, m; assign n = $typename(x); assign m = $typename(s); endmodule", "bit_typedef.sv");
    var text = rt.GetFactory(UhdmObjectType.BitTypespec).Where(t => t.GetFieldList("Ranges").Count > 0).ToList();
    AssertTrue(text.Count > 0, "the outer dimension made the type four-state");
});

RunTest("indices_inside_a_mixed_structure_path_are_kept", () =>
{
    var rt = ElabOk("module t; typedef struct { string n; int v; } e_t; typedef struct { e_t e[2]; } r_t; r_t r; int i; initial begin r.e[1].v = 1; r.e[i].v = 2; end endmodule", "record_path.sv");
    var paths = rt.GetFactory(UhdmObjectType.HierPath).Where(p => p.GetFieldList("Path_elems").Count == 3).ToList();
    AssertEq(paths.Count, 2);
    foreach (var path in paths) AssertEq(path.GetFieldList("Path_elems")[1].ObjectType, UhdmObjectType.BitSelect);
});

RunTest("stream_of_an_interface_structure_member_has_a_width", () =>
{
    ElabOk("interface b; struct packed { logic [31:0] x; logic [7:0] y; } s; endinterface module t; b u(); byte q[$]; initial q = {>>{u.s.x}}; endmodule", "stream_member.sv");
});

RunTest("array_patterns_of_strings_have_one_operand_for_each_element", () =>
{
    var rt = ElabOk("""module t; typedef struct { string n[3][2]; } r_t; r_t r; initial r.n = '{1: '{"a", "b"}, default: "z"}; endmodule""", "string_rows.sv");
    var rows = rt.GetFactory(UhdmObjectType.Assignment).Select(a => a.GetFieldRef("Rhs")!).Single(r => r.GetFieldList("Operands").Count == 3);
    var text = rows.GetFieldList("Operands").Select(row => string.Join(',', row.GetFieldList("Operands").Select(v => v.GetFieldString("VpiValue"))));
    AssertEq(string.Join('|', text), "STRING:z,STRING:z|STRING:a,STRING:b|STRING:z,STRING:z");
});

RunTest("class_array_elements_with_several_dimensions_have_one_select", () =>
{
    var rt = ElabOk("module t; class c; string s[2][3]; endclass c h; int i; initial begin h = new; h.s[i][2] = \"x\"; h.s[1][0] = \"y\"; end endmodule", "class_rows.sv");
    var selects = rt.GetFactory(UhdmObjectType.BitSelect).Where(s => s.Name == "s").ToList();
    AssertEq(selects.Count, 2);
    foreach (var select in selects) AssertEq(select.GetFieldRef("VpiIndex")!.GetFieldList("Operands").Count, 2);
});

RunTest("constant_function_without_statements_returns_x", () =>
{
    var rt = ElabOk("module t; function integer f(); endfunction function logic [3:0] g(); endfunction localparam W = f(); localparam logic [7:0] N = g(); endmodule", "empty_function.sv");
    var values = rt.GetFactory(UhdmObjectType.Constant).Select(c => c.GetFieldString("VpiValue")).ToHashSet();
    AssertEq(values.Contains("BIN:" + new string('x', 32)), true);
    AssertEq(values.Contains("BIN:0000xxxx"), true);
});

RunTest("structure_members_keep_nested_resizable_dimensions", () =>
{
    var rt = ElabOk("module t; typedef struct { string s[2][$]; int d[][]; } r_t; r_t r; initial begin r.s[1].push_back(\"a\"); r.d = '{'{1, 2}, '{3}}; end endmodule", "nested_members.sv");
    string Kinds(string name)
    {
        var type = rt.GetFactory(UhdmObjectType.TypespecMember).First(m => m.Name == name).GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec");
        var kinds = new List<long>();
        for (; type is { ObjectType: UhdmObjectType.ArrayTypespec }; type = type.GetFieldRef("Elem_typespec")!.GetFieldRef("Actual_typespec")) kinds.Add(type.GetFieldInt("VpiArrayType"));
        return string.Join(',', kinds);
    }
    AssertEq(Kinds("s"), $"{UhdmVpi.VpiStaticArray},{UhdmVpi.VpiQueueArray}");
    AssertEq(Kinds("d"), $"{UhdmVpi.VpiDynamicArray},{UhdmVpi.VpiDynamicArray}");
});

RunTest("illegal_code_is_refused", () =>
{
    static string Errors(string src, bool noTiming = false, string top = "t") =>
        UhdmElaborator.Elaborate([SyntaxTree.FromText(src, "legal.sv")], new ElaborationOptions { TopModule = top, NoTiming = noTiming }) is var r
            ? string.Join("\n", r.Errors) : string.Empty;
    static void Refused(string src, string expected, bool noTiming = false, string top = "t") =>
        AssertTrue(Errors(src, noTiming, top).Contains(expected, StringComparison.Ordinal), $"expected {expected}, got '{Errors(src, noTiming, top)}' for {src}");
    static void Accepted(string src, bool noTiming = false) => AssertEq(Errors(src, noTiming), "", $"'{Errors(src, noTiming)}' for {src}");

    // A static subroutine that can suspend cannot hold a reference.
    Refused("module t; int v; task f(ref int x); x = #1 1; endtask initial f(v); endmodule", "VFE_STATIC_REF_ARGUMENT legal.sv:1");
    Refused("package p; task f(const ref int x); wait (x == 1); endtask endpackage\nmodule t; int v; initial p::f(v); endmodule", "VFE_STATIC_REF_ARGUMENT legal.sv:1");
    Refused("module t; int v; event e; task f; ref int x; @e x = 1; endtask initial f(v); endmodule", "VFE_STATIC_REF_ARGUMENT");
    Refused("module automatic t; int v; task static f(ref int x); #1 x = 1; endtask initial f(v); endmodule", "VFE_STATIC_REF_ARGUMENT");
    Accepted("module t; int v; task f(ref int x); x = 1; endtask initial f(v); endmodule");
    Accepted("class C #(int K = 1); static function int g(); return K; endfunction endclass\nmodule t; int v; function void f(ref int x); x = C#(2)::g(); endfunction initial f(v); endmodule");
    Accepted("module t; int v; task automatic f(ref int x); #1 x = 1; endtask initial f(v); endmodule");
    Accepted("module automatic t; int v; if (1) begin : g task f(ref int x); #1 x = 1; endtask initial f(v); end endmodule");
    Accepted("package automatic p; task f(ref int x); #1 x = 1; endtask endpackage\nmodule t; int v; initial p::f(v); endmodule");
    Accepted("class C; task f(ref int x); #1 x = 1; endtask static task g(ref int x); #1 x = 2; endtask endclass\nmodule t; int v; C c = new; initial begin c.f(v); C::g(v); end endmodule");

    // Only tasks, void functions and class methods can drop the parentheses.
    Refused("module t; int v; function int f(); return 1; endfunction initial v = f + 1; endmodule", "VFE_CALL_PARENTHESES legal.sv:1");
    Accepted("module t; int v; function int f(); f = 1; if (f > 0) f = f + 1; endfunction function void g(); endfunction task h; endtask initial begin v = f(); g; h; end endmodule");
    Accepted("class C; int k; function int get(); return k; endfunction function int two(); return get + get; endfunction endclass\nmodule t; C c = new; int v; initial v = c.two; endmodule");

    // Fixed-size streams must fit. Sizes known only at run time are left alone.
    Refused("module t; byte a[4]; logic [30:0] n; initial {>>{a}} = n; endmodule", "VFE_STREAM_WIDTH");
    Refused("module t; byte a[4]; logic [30:0] n; initial n = {>>{a}}; endmodule", "VFE_STREAM_WIDTH");
    Refused("module t; byte a[4]; logic [30:0] n; assign n = {<<8{a}}; endmodule", "VFE_STREAM_WIDTH");
    Accepted("module t; byte a[4], q[$], d[]; int w; logic [39:0] m; initial begin {>>{a}} = w; w = {<<8{a}}; m = {>>{a}}; q = {>>{w}}; {>>{q}} = m; w = {>>{q}}; {>>{w}} = m; d = {>>{m}}; end endmodule");

    // Modports name items of their interface.
    Refused("interface b; logic a; modport m(input a, output nosuch); endinterface\nmodule t; b i(); endmodule", "VFE_MODPORT_NAME legal.sv:1");
    Refused("interface b; logic a; modport m(input .x(other.a)); endinterface\nmodule t; b i(); endmodule", "VFE_MODPORT_NAME");
    Accepted("interface c; logic q; endinterface\ninterface b(input logic clk); parameter W = 2; logic [W-1:0] d; struct packed {logic a;} s; c sub(); assign late = 1; for (genvar g = 0; g < 2; g++) begin : gb logic z; end modport m(input clk, late, output d, input .x(d[0]), .y(s.a), .z(~d), .w(W)); endinterface\nmodule t; logic clk; b i(clk); endmodule");

    // Severity tasks stop elaboration only where they are elaborated.
    Refused("module t; parameter W = 3; if (W < 4) $error(\"W is %0d\", W); endmodule", "VFE_USER_ERROR legal.sv:1 $error: W is 3");
    Refused("module t; $fatal(1, \"stop\"); endmodule", "VFE_USER_ERROR legal.sv:1 $fatal: stop");
    Refused("module t; function int f(int k); if (k > 2) $fatal(1, \"k=%0d\", k); return k; endfunction localparam X = f(7); endmodule", "VFE_USER_FATAL legal.sv:1 f called $fatal: \"k=7\"");
    Accepted("module t; parameter W = 4; if (W < 4) $error(\"W\"); $info(\"ok\"); $warning(\"hm\"); function int f(int k); if (k > 2) $fatal(1, \"k\"); return k; endfunction localparam X = f(1); endmodule");

    Refused("module t; endmodule\nconfig c; design t; instance u.x liblist work; endconfig", "VFE_CONFIG_INSTANCE legal.sv:2", top: "c");

    // Without timing support nothing may suspend. Clocked logic and plain delays still build.
    foreach (var body in new[] { "@e;", "wait (k == 1);", "fork k = 1; k = 2; join", "fork k = 1; join_none", "wait fork;", "m.put(1);", "s.get();", "p.kill();", "p = process::self();" })
    {
        string src = $"module t; event e; int k; mailbox #(int) m = new; semaphore s = new; process p; initial begin {body} end endmodule";
        Refused(src, "VFE_NO_TIMING legal.sv:1", noTiming: true);
        Accepted(src);
    }
    Refused("module t(input clk, a); assert property (@(posedge clk) s_eventually a); endmodule", "VFE_NO_TIMING", noTiming: true);
    Accepted("module t(input clk, input [3:0] d, output logic [3:0] q); int k; mailbox #(int) m = new; always @(posedge clk) q <= #1 d; always_ff @(posedge clk) fork k <= 1; join initial begin #1 k = 2; void'(m.try_put(1)); end\n// verilator timing_off\ninitial begin @(posedge clk); wait (k == 1); end\n// verilator timing_on\nendmodule", noTiming: true);
});

RunTest("wide_constant_loop_frees_intermediate_values", () =>
{
    // Each iteration makes two 8,192-byte values. An evaluator that keeps them all holds 80 MB.
    const string src = """
        module t;
          function automatic logic [65535:0] f(int n);
            logic [65535:0] s = 1;
            for (int i = 0; i < n; i++) s = (s << 1) ^ s;
            return s;
          endfunction
          localparam logic [65535:0] P = f(5000);
          localparam int LOW = P[0];
        endmodule
        """;
    long peak = 0;
    using var stop = new ManualResetEventSlim();
    long start = GC.GetTotalMemory(forceFullCollection: true);
    var sampler = new Thread(() =>
    {
        while (!stop.Wait(20)) peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true) - start);
    });
    sampler.Start();
    try { AssertParams(src, "wide_loop.sv", ("LOW", "INT:1/32")); }
    finally { stop.Set(); sampler.Join(); }
    AssertTrue(peak < 40_000_000, $"{peak / 1_000_000} MB stayed live during elaboration");
});

RunTest("finished_design_is_not_kept_alive", () =>
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static (WeakReference Tree, WeakReference Graph) Build()
    {
        var tree = SyntaxTree.FromText("module t; logic [7:0] a; endmodule", "released.sv");
        return (new(tree), new(UhdmElaborator.Elaborate(tree).Database));
    }
    var (tree, graph) = Build();
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    AssertTrue(!tree.IsAlive, "the syntax tree is still reachable");
    AssertTrue(!graph.IsAlive, "the UHDM database is still reachable");
});

RunTest("package_qualified_names_resolve_without_an_import", () =>
{
    AssertParams("""
        package base; typedef logic [2:0] b_t; endpackage
        package p;
          import base::*;
          typedef logic [6:0] w_t;
          localparam int K = 5;
          function automatic int add(int a); return a + K; endfunction
          function automatic real half(int a); return a / 2.0; endfunction
        endpackage
        module t;
          localparam p::w_t A = 100;
          localparam int B = p::add(2), C = $bits(p::w_t), D = $bits(p::b_t);
          localparam int E = int'(p::half(9) * 2.0);
          p::w_t [1:0] pair;
          localparam int F = $bits(pair);
        endmodule
        """, "qualified.sv", ("B", "INT:7/32"), ("C", "INT:7/32"), ("E", "INT:9/32"), ("F", "INT:14/32"));
});

RunTest("shared_package_imports_keep_scopes_separate", () =>
{
    // Both packages are large enough to be shared rather than copied.
    string Items(string prefix, int from) => string.Join(" ", Enumerable.Range(0, 20).Select(i => $"localparam int {prefix}{i} = {from + i};"));
    var (values, errors) = ElabParams($$"""
        package p; {{Items("A", 100)}} endpackage
        package q; import p::*; {{Items("B", 200)}} localparam int LAST = A19 + B19; endpackage
        module sub #(parameter int K = 0); import p::*; localparam int A3 = K; localparam int S = A3 + A4; endmodule
        module t;
          import p::*; import q::*;
          localparam int A5 = 7;
          localparam int T = A3 + A5 + B1 + LAST;
          sub #(1) one(); sub #(2) two();
        endmodule
        """, "shared_imports.sv");
    AssertEq(errors, string.Empty);
    AssertEq(values["T"], $"INT:{103 + 7 + 201 + 338}/32");
    var rt = ElabOk($$"""
        package p; {{Items("A", 100)}} endpackage
        module sub #(parameter int K = 0); import p::*; localparam int A3 = K; localparam int S = A3 + A4; endmodule
        module t; sub #(1) one(); sub #(2) two(); endmodule
        """, "shared_imports_instances.sv");
    AssertEq(string.Join(",", rt.GetFactory(UhdmObjectType.Parameter).Where(x => x.Name == "S").Select(x => x.GetFieldString("VpiValue")).Order().Distinct()), "INT:105,INT:106");
});

RunTest("wildcard_import_does_not_copy_the_package_per_instance", () =>
{
    static long Allocated(int instances)
    {
        string items = string.Join(" ", Enumerable.Range(0, 1000).Select(i => $"localparam int C{i} = {i};"));
        var tree = SyntaxTree.FromText($"package p; {items} endpackage module sub; import p::*; localparam int L = C7; endmodule " +
            $"module t; {string.Join(" ", Enumerable.Range(0, instances).Select(i => $"sub s{i}();"))} endmodule", "import_cost.sv");
        long before = GC.GetTotalAllocatedBytes(precise: true);
        AssertTrue(UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t" }).Ok, "elaborates");
        return GC.GetTotalAllocatedBytes(precise: true) - before;
    }
    Allocated(1);
    long each = (Allocated(60) - Allocated(10)) / 50;
    // Copying the 1,000 parameters costs more than 100 KB for each instance.
    AssertTrue(each < 40_000, $"{each} bytes for each instance");
});

RunTest("operation_keeps_operand_order_across_slot_and_list_growth", () =>
{
    var db = new UhdmDatabase();
    var op = db.Create(UhdmObjectType.Operation);
    for (int i = 0; i < 17; ++i)
    {
        var arg = db.Create(UhdmObjectType.Constant);
        arg.SetInt("VpiSize", i + 1);
        op.AddListRef("Operands", arg);
        if (i == 1) op.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
        if (i == 2) op.SetInt("VpiSize", 153);
    }
    var saved = UhdmDatabase.Load(db.ToPackedBytes()).GetFactory(UhdmObjectType.Operation).Single();
    AssertEq(saved.GetFieldInt("VpiSize"), 153L, "total width");
    AssertEq(saved.GetFieldInt("VpiOpType"), (long)UhdmVpi.VpiConcatOp, "operator");
    AssertTrue(saved.GetFieldList("Operands").Select(x => (int)x.GetFieldInt("VpiSize"))
        .SequenceEqual(Enumerable.Range(1, 17)), "operand order");
});

RunTest("node_fields_set_in_any_order_survive_a_save", () =>
{
    string[] ints = ["VpiSize", "VpiDirection", "VpiConstType", "VpiOpType", "VpiArrayType"];
    string[] texts = ["VpiValue", "VpiFullName", "VpiDefName", "VpiName", "VpiDecompile"];
    // A class only has some of these fields, and setting one it lacks throws.
    static bool Set(Action set)
    {
        try { set(); return true; }
        catch (ArgumentException) { return false; }
    }
    var expected = new List<(UhdmNode Node, UhdmDatabase Graph, string Field, string Value)>();
    foreach (var type in Enum.GetValues<UhdmObjectType>())
    {
        // One graph for each, because a graph with a design is saved without the nodes that nothing refers to.
        var db = new UhdmDatabase();
        UhdmNode? node = null;
        if (!Set(() => node = db.Create(type)) || node is null) continue;
        foreach (bool last in (bool[])[false, true])
        {
            for (int i = 0; i < ints.Length; i++)
                if (Set(() => node.SetInt(ints[i], last ? i + 1 : 100)) && last) expected.Add((node, db, ints[i], $"{i + 1}"));
            for (int i = 0; i < texts.Length; i++)
                if (Set(() => node.SetString(texts[i], last ? $"{type}_{i}" : "old")) && last) expected.Add((node, db, texts[i], $"{type}_{i}"));
        }
    }
    AssertTrue(expected.Count > 300, $"only {expected.Count} fields");
    var loadedGraphs = expected.Select(e => e.Graph).Distinct().ToDictionary(g => g, g => UhdmDatabase.Load(g.ToPackedBytes()));
    foreach (var (node, graph, field, value) in expected)
    {
        var loaded = loadedGraphs[graph];
        bool number = char.IsAsciiDigit(value[0]);
        foreach (var n in (UhdmNode[])[node, loaded.GetFactory(node.ObjectType).Single()])
            AssertEq(number ? n.GetFieldInt(field).ToString() : n.GetFieldString(field), value, $"{node.ObjectType}.{field}");
    }
});

RunTest("equal_types_and_constants_are_saved_once", () =>
{
    var tree = ParseOk("""
        module leaf(input logic [7:0] a, output logic [7:0] y);
          logic [7:0] kept;
          assign kept = a + 8'd3;
          assign y = kept;
        endmodule
        module t;
          logic [7:0] w [0:15];
          for (genvar i = 1; i < 16; i++) begin : g
            leaf u(.a(w[i - 1]), .y(w[i]));
          end
          logic signed [7:0] s;
        endmodule
        """);
    var db = UhdmElaborator.Elaborate([tree], new ElaborationOptions { TopModule = "t" }).Database;
    byte[] first = db.ToPackedBytes();
    AssertTrue(first.AsSpan().SequenceEqual(db.ToPackedBytes()), "saving must not change the graph");
    var loaded = UhdmDatabase.Load(first);

    int before = db.GetFactory(UhdmObjectType.LogicTypespec).Count, after = loaded.GetFactory(UhdmObjectType.LogicTypespec).Count;
    AssertTrue(after * 4 < before, $"{after} of {before} types were saved");
    AssertEq(loaded.GetFactory(UhdmObjectType.ModuleInst).Count, db.GetFactory(UhdmObjectType.ModuleInst).Count);
    AssertEq(loaded.GetFactory(UhdmObjectType.LogicVar).Count, db.GetFactory(UhdmObjectType.LogicVar).Count);

    // Every reference still leads to a node with the same content.
    static string Show(UhdmNode? node, int depth)
    {
        if (node is null) return "-";
        var text = new System.Text.StringBuilder($"{node.ClassName} {node.Name}:{node.LineNo}:{node.ColumnNo}");
        foreach (string field in (string[])["VpiSize", "VpiSigned", "VpiConstType", "VpiOpType", "VpiDirection"]) text.Append($" {node.GetFieldInt(field)}");
        text.Append(' ').Append(node.GetFieldString("VpiValue"));
        if (depth == 0) return text.ToString();
        foreach (string field in (string[])["Typespec", "Actual_typespec", "Left_expr", "Right_expr", "Lhs", "Rhs", "High_conn", "Low_conn", "Actual_group"])
            if (node.GetFieldRef(field) is { } one) text.Append($" {field}({Show(one, depth - 1)})");
        foreach (string field in (string[])["Ranges", "Operands", "Ports", "Variables", "Cont_assigns", "Modules", "Gen_scope_arrays", "Gen_scopes"])
            foreach (var item in node.GetFieldList(field)) text.Append($" {field}[{Show(item, depth - 1)}]");
        return text.ToString();
    }
    string shown = Show(db.Designs[0].Many(UhdmVpi.UhdmtopModules)[0], 9);
    AssertTrue(shown.Contains("Ranges[range") && shown.Contains("module_inst"), shown);
    AssertEq(Show(loaded.Designs[0].Many(UhdmVpi.UhdmtopModules)[0], 9), shown);
});

RunTest("constant_conditions_stay_apart_when_saved", () =>
{
    // The reader counts how often each branch of each instance runs under the condition's node.
    var tree = ParseOk("""
        module leaf(input logic clk, output logic [7:0] y);
          always_ff @(posedge clk) begin
            if (0) y <= 8'd1; else y <= 8'd2;
            while (0) y <= 8'd3;
            case (1) 1'b0: y <= 8'd4; default: y <= 1'b1 ? y : 8'd5; endcase
          end
        endmodule
        module t(input logic clk, output logic [7:0] y [0:2]);
          leaf a(.clk, .y(y[0])), b(.clk, .y(y[1])), c(.clk, .y(y[2]));
        endmodule
        """);
    var db = UhdmElaborator.Elaborate([tree], new ElaborationOptions { TopModule = "t" }).Database;
    var loaded = UhdmDatabase.Load(db.ToPackedBytes());
    var conditions = new List<UhdmNode>();
    foreach (var type in (UhdmObjectType[])[UhdmObjectType.IfElse, UhdmObjectType.WhileStmt, UhdmObjectType.CaseStmt])
    {
        var statements = loaded.GetFactory(type);
        AssertEq(statements.Count, 3);
        conditions.AddRange(statements.Select(s => s.GetFieldRef("VpiCondition")!));
    }
    var choices = loaded.GetFactory(UhdmObjectType.Operation).Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiConditionOp).ToList();
    AssertEq(choices.Count, 3);
    conditions.AddRange(choices.Select(o => o.GetFieldList("Operands")[0]));
    AssertTrue(conditions.All(c => c.ObjectType == UhdmObjectType.Constant), "expected constant conditions");
    AssertEq(conditions.Distinct(ReferenceEqualityComparer.Instance).Count(), 12);
});

RunTest("interface_port_selects_whole_elements", () =>
{
    // The parameter of the interface is a record, and every select names one element or byte.
    var tree = ParseOk("""
        typedef struct packed { bit [7:0] N; bit [7:0] W; } size_t;
        interface bus #(parameter size_t SIZE = '{N: 2, W: 3}) ();
          logic [SIZE.N-1:0][SIZE.W-1:0] lanes;
          logic [3:0][11:0] rows [0:2];
          modport source(output lanes, rows);
        endinterface
        module leaf #(parameter size_t SIZE = '{N: 2, W: 3}) (bus.source m, input logic [11:0] v, input logic [1:0] s);
          for (genvar i = 0; i < SIZE.N; i++) begin : g
            always_comb m.lanes[i] = v;
          end
          always_comb begin m.rows[1][s] = v; m.rows[2][3] = v; end
        endmodule
        module t(input logic [11:0] v, input logic [1:0] s);
          localparam size_t SIZE = '{N: 4, W: 12};
          bus #(.SIZE(SIZE)) link();
          leaf #(.SIZE(SIZE)) l(.m(link), .v, .s);
        endmodule
        """);
    var db = UhdmElaborator.Elaborate([tree], new ElaborationOptions { TopModule = "t" }).Database;
    var targets = db.GetFactory(UhdmObjectType.Assignment).Select(a => a.GetFieldRef("Lhs")!).ToList();
    AssertEq(targets.Count, 6);
    static long Constant(UhdmNode? node) => long.Parse(node!.GetFieldString("VpiValue").Split(':')[1], System.Globalization.CultureInfo.InvariantCulture);
    foreach (var target in targets)
    {
        long width = target.ObjectType == UhdmObjectType.PartSelect
            ? Constant(target.GetFieldRef("Left_range")) - Constant(target.GetFieldRef("Right_range")) + 1
            : target.ObjectType == UhdmObjectType.IndexedPartSelect ? Constant(target.GetFieldRef("Width_expr")) : 1;
        AssertEq(width, 12L);
    }
    AssertEq(targets.Count(t => t.ObjectType == UhdmObjectType.IndexedPartSelect), 1);
});

RunTest("size_limits_follow_the_file_but_stop_damaged_ones", () =>
{
    // A graph over the old fixed limit of 128 MB, mostly text.
    var writer = new CapnpMessageWriter();
    int root = writer.AllocateStruct(0, 0, 1);
    int list = writer.AllocatePointerList(root, 40);
    string text = new('x', 4_000_000);
    for (int i = 0; i < 40; i++) writer.WriteText(list + i, text);
    byte[] packed = writer.ToPackedBytes();
    var texts = CapnpMessageReader.FromPacked(packed).GetRootStruct().ReadList(0);
    AssertEq(texts.Count, 40);
    AssertTrue(texts.ReadText(39) == text, "the last text differs");

    // 200 KB of zero runs stand for 200 MB.
    var zeros = new byte[200_000];
    for (int i = 1; i < zeros.Length; i += 2) zeros[i] = 0xFF;
    AssertTrue(CapnpPackedStream.TryUnpack(zeros).TryGetError(out var error) && error.Message.Contains("exceeds size limit"), "expected the size limit");

    // A list of half a billion elements without any words.
    foreach (ulong pointer in (ulong[])[1UL | 7UL << 32, 1UL | 0x1FFFFFFFUL << 35])
    {
        byte[] raw = new byte[4 * 8];
        ulong[] words = [3UL << 32, 1UL << 48, pointer, 0x1FFFFFFFUL << 2];
        for (int w = 0; w < 4; w++) BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(w * 8), words[w]);
        bool refused = false;
        try { _ = CapnpMessageReader.FromUnpacked(raw).GetRootStruct().ReadList(0); }
        catch (InvalidDataException) { refused = true; }
        AssertTrue(refused, "expected the word budget to stop a hollow list");
    }
});

RunTest("nested_macro_arguments_paste_and_stringify", () =>
{
    AssertParams("""
        `define ADD(a, b) ((a) + (b))
        `define NAME(p, s) p``_``s
        `define SHOW(x) `"x and a``x`"
        `define PLAIN 40
        `define DEF(a = 3, b = `ADD(1, 1)) `ADD(a, b)
        module t;
          localparam int `NAME(sum, 1) = `ADD(`ADD(1, `ADD(2, 3)), `ADD(`PLAIN, 5));
          localparam int `NAME(sum, 2) = `DEF() + `DEF(10) + `DEF(, 20);
          localparam int SAME = `SHOW(5) == "5 and a5";
        endmodule
        """, "macro_nesting.sv", ("sum_1", "INT:51/32"), ("sum_2", "INT:40/32"), ("SAME", "INT:1/32"));
});

RunTest("packed_array_of_structs_in_a_child_instance_selects_the_member", () =>
{
    var tree = SyntaxTree.FromText("""
        typedef struct packed { logic valid; logic [3:0] tag; logic [7:0] data; } item_t;
        module lanes #(parameter int N = 2); item_t [N-1:0] down; endmodule
        module middle; lanes #(3) one(); endmodule
        module t; middle m(); wire [3:0] a = m.one.down[2].tag; endmodule
        """, "remote_packed.sv");
    var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t" });
    AssertTrue(result.Ok, "elaborates");
    var bounds = result.Database.GetFactory(UhdmObjectType.PartSelect)
        .Select(n => (n.GetFieldBool("VpiStructMember"), n.GetFieldRef("Left_range")!.GetFieldString("VpiValue"),
            n.GetFieldRef("Right_range")!.GetFieldString("VpiValue"))).ToArray();
    AssertTrue(bounds.Any(b => b.Item1 && b.Item2.EndsWith(":11") && b.Item3.EndsWith(":8")), "tag member");
    AssertTrue(bounds.Any(b => !b.Item1 && b.Item2.EndsWith(":38") && b.Item3.EndsWith(":26")), "third element");
});

RunTest("call_with_unknown_constant_argument_is_not_folded", () =>
{
    var tree = SyntaxTree.FromText("""
        module t;
          typedef enum logic [1:0] {ZERO, ONE, XXX = 2'bxx} num_t;
          function automatic logic f(input num_t n = XXX); return n == ONE; endfunction
          logic a, b, c, d;
          initial begin a = f(ONE); b = f(XXX); c = f(); d = f(num_t'(2'b0x)); end
        endmodule
        """, "unknown_argument.sv");
    var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t" });
    AssertTrue(result.Ok, "elaborates");
    var values = result.Database.GetFactory(UhdmObjectType.Assignment)
        .Select(n => n.GetFieldRef("Rhs")!.ObjectType).ToArray();
    AssertTrue(values is [UhdmObjectType.Constant, UhdmObjectType.FuncCall, UhdmObjectType.FuncCall, UhdmObjectType.FuncCall], string.Join(" ", values));
});

RunTest("long_inheritance_chain_costs_the_same_for_each_class", () =>
{
    static long Allocated(int classes)
    {
        string chain = string.Join(" ", Enumerable.Range(1, classes).Select(i => $"class c{i} extends c{i - 1}; int m{i}; endclass"));
        var tree = SyntaxTree.FromText($"package p; class c0; int m0; endclass {chain} endpackage module t; import p::*; c{classes} h; endmodule", "chain.sv");
        long before = GC.GetTotalAllocatedBytes(precise: true);
        AssertTrue(UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t" }).Ok, "elaborates");
        return GC.GetTotalAllocatedBytes(precise: true) - before;
    }
    Allocated(5);
    long small = Allocated(50), large = Allocated(200);
    AssertTrue(large < small * 6, $"4 times the classes allocated {(double)large / small:F1} times as much");
});

RunTest("coverage_controls_keep_their_place_in_the_source", () =>
{
    var rt = ElabOk("""
        module t(input logic clk);
          logic s /*verilator fsm_state*/;
          // verilator coverage_off
          always_ff @(posedge clk) begin
            // verilator coverage_block_off
            s <= !s;
          end
          // verilator coverage_on
          // verilator coverage_offline is not a control, and neither is coverage_off
        endmodule
        """, "coverage_controls.sv");
    AssertEq(string.Join(" ", rt.GetFactory(UhdmObjectType.Attribute).Where(a => a.Name.StartsWith("vfe.pragma.", StringComparison.Ordinal))
            .OrderBy(a => a.LineNo).Select(a => $"{a.Name["vfe.pragma.".Length..]}@{a.LineNo}:{a.ColumnNo}")),
        "fsm_state@2:11 coverage_off@3:3 coverage_block_off@5:5 coverage_on@8:3");
});

RunTest("coverage_controls_before_a_directive_count", () =>
{
    var rt = ElabOk("""
        `define TAKEN
        module t(input logic clk);
          logic s;
        `ifdef TAKEN
          // verilator coverage_off
        `else
          // verilator coverage_on
        `endif
        `ifndef TAKEN
          // verilator coverage_off
        `endif
          // verilator coverage_on
        `define BODY 1 /*verilator coverage_off*/ + 1
          always_ff @(posedge clk) begin
        `ifdef TAKEN
            /*verilator coverage_block_off*/
        `endif
            s <= !s;
          end
        endmodule
        """, "coverage_directives.sv");
    AssertEq(string.Join(" ", rt.GetFactory(UhdmObjectType.Attribute).Where(a => a.Name.StartsWith("vfe.pragma.", StringComparison.Ordinal))
            .OrderBy(a => a.LineNo).Select(a => $"{a.Name["vfe.pragma.".Length..]}@{a.LineNo}:{a.ColumnNo}")),
        "coverage_off@5:3 coverage_on@12:3 coverage_block_off@16:5");
});

RunTest("covered_sequences_differ_from_covered_properties", () =>
{
    var rt = ElabOk("""
        module t(input logic clk, a);
          p: cover property (@(posedge clk) a ##[1:2] a);
          s: cover sequence (@(posedge clk) a ##[1:2] a);
        endmodule
        """, "cover_sequence.sv");
    AssertEq(string.Join(",", rt.GetFactory(UhdmObjectType.Cover).OrderBy(c => c.Name, StringComparer.Ordinal)
        .Select(c => $"{c.Name}={c.GetFieldBool("VpiIsCoverSequence")}")), "p=False,s=True");
});

RunTest("packed_structure_arrays_name_their_element_type", () =>
{
    var rt = ElabOk("module t; typedef struct packed {logic hi; logic [1:0] lo;} pair_t; pair_t [1:0] pairs; endmodule", "packed_pairs.sv");
    var pairs = rt.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.Name.EndsWith('t')).GetFieldList("Variables").Single(v => v.Name == "pairs");
    var element = pairs.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Elem_typespec")!.GetFieldRef("Actual_typespec")!;
    AssertEq(string.Join(",", element.GetFieldList("Members").Select(m => m.Name)), "hi,lo");
});

RunTest("unnamed_blocks_with_declarations_are_numbered_in_source_order", () =>
{
    var tree = SyntaxTree.FromText("""
        module t;
          initial begin
            begin int a; end
            if (0) begin int b; end
            for (int i = 0; i < 2; i++) $display("%m");
            begin $display("plain"); end
          end
          class c; function void f; begin int d; end endfunction endclass
          task automatic k; begin int e; end endtask
        endmodule
        """, "unnamed.sv");
    var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t" });
    AssertTrue(result.Ok, "elaborates");
    var names = result.Database.GetFactory(UhdmObjectType.Attribute).Where(n => n.Name == "vfe.unnamed_block.1")
        .Select(n => n.GetFieldString("VpiValue")).Order().ToArray();
    AssertEq(string.Join(' ', names), "unnamedblk1 unnamedblk1 unnamedblk2 unnamedblk3 unnamedblk4", "block names");
});

RunTest("bare_generate_block_adds_no_scope", () =>
{
    var tree = SyntaxTree.FromText("""
        module leaf; endmodule
        module t;
          begin
            localparam int A = 5;
            leaf u();
          end
          if (1) begin localparam int B = A + 1; end
          int taken;
          begin int taken; end
        endmodule
        """, "bare_generate.sv");
    var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t" });
    AssertTrue(result.Ok, string.Join("; ", result.Errors));
    // The second block repeats a name, so it keeps a scope of its own.
    AssertEq(string.Join(' ', result.Database.GetFactory(UhdmObjectType.GenScope).Select(n => n.Name)), "genblk1 genblk2");
    var top = result.Database.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules").Single();
    AssertEq(top.GetFieldList("Modules").Single().Name, "u");
});

RunTest("library_map_declares_configurations_and_ranks_its_paths", () =>
{
    string dir = Directory.CreateTempSubdirectory("vfe_libmap").FullName;
    try
    {
        string map = Path.Combine(dir, "lib.map");
        File.WriteAllText(map, "library wide ./*.v;\nlibrary exact m2.v; /* end */\nconfig cfg;\n  design t;\nendconfig\n");
        List<SyntaxTree> trees = [];
        foreach (var (name, text) in new[] { ("m1.v", "module m1; endmodule"), ("m2.v", "module m2; endmodule"), ("top.sv", "module t; m1 a(); m2 b(); endmodule") })
        {
            File.WriteAllText(Path.Combine(dir, name), text);
            trees.Add(SyntaxTree.FromFile(Path.Combine(dir, name)));
        }
        var result = UhdmElaborator.Elaborate(trees, new ElaborationOptions { TopModule = "cfg", LibMapFiles = [map] });
        AssertTrue(result.Ok, string.Join("; ", result.Errors));
        var top = result.Database.GetFactory(UhdmObjectType.Design).Single().GetFieldList("TopModules").Single();
        AssertEq(string.Join(' ', top.GetFieldList("Modules").Select(m => m.GetFieldString("VpiDefName"))), "wide@m1 exact@m2", "libraries");
    }
    finally { Directory.Delete(dir, true); }
});

RunTest("timing_directives_turn_delays_off_by_line", () =>
{
    List<CaseDirective> cases = [];
    List<TimingDirective> timing = [];
    AssertTrue(VerilatorConfig.Parse("`verilator_config\ntiming_off --file \"*/clocked.sv\"\ntiming_on -file \"*/clocked.sv\" -lines 3\n", cases, timing) is null, "file is read");
    AssertTrue(VerilatorConfig.Parse("`verilator_config\ntiming_off -lines x\n", [], []) is not null, "a bad line is refused");
    var tree = SyntaxTree.FromText("module t; int x;\ninitial #1 x = 1;\ninitial #2 x = 2;\ninitial #3 x = 3;\nendmodule", "rtl/clocked.sv");
    var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t", TimingDirectives = timing });
    AssertTrue(result.Ok, string.Join("; ", result.Errors));
    AssertEq(string.Join(' ', result.Database.GetFactory(UhdmObjectType.DelayControl).Select(n => n.LineNo)), "3", "delays kept");
});

RunTest("file_macro_escapes_backslashes", () =>
{
    var tree = SyntaxTree.FromText("""
        `line 7 "C:\\tmp\\new.v" 0
        module t;
          initial $display(`__FILE__);
        endmodule
        """, "file_macro.sv");
    var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t" });
    var call = result.Database.GetFactory(UhdmObjectType.SysTaskCall).Single();
    AssertEq(call.GetFieldList("Tf_call_args").Single().GetFieldString("VpiValue"), @"STRING:C:\tmp\new.v");
    AssertEq(call.File + ":" + call.LineNo, @"C:\tmp\new.v:8");
});

RunTest("type_key_reaches_nested_records", () =>
{
    var tree = SyntaxTree.FromText("""
        module t;
          struct { int a; struct { int b; shortint c; } in; } v;
          initial v = '{int: 10, default: 5};
        endmodule
        """, "type_key.sv");
    var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t" });
    AssertTrue(result.Ok, string.Join("; ", result.Errors));
    var items = result.Database.GetFactory(UhdmObjectType.Assignment).Single().GetFieldRef("Rhs")!.GetFieldList("Operands");
    AssertEq(string.Join(' ', items.Select(n => n.GetFieldString("VpiDecompile"))), "10 10 5");
});

RunTest("verilator_public_comments_and_systemc_blocks_are_collected", () =>
{
    var found = new VerilatorMetacomments();
    var tree = SyntaxTree.FromText("""
        `define RW /*verilator public_flat_rw*/
        `systemc_header
        extern "C" int check(); // `RW stays text
        `verilog
        module t(input a /*verilator public_flat_rd*/);
          logic [3:0] b `RW, c;
          wire \d.e  /*verilator public_flat_rw*/ /*verilator forceable*/;
        endmodule
        module u; /*verilator public_module*/
        endmodule
        """, "marks.sv", new ParseOptions { Preprocessor = new PreprocessorOptions { Metacomments = found } });
    AssertTrue(tree.Diagnostics.Count == 0, "the block is not parsed as SystemVerilog");
    AssertEq(string.Join(" ", found.Marks.Select(m => $"{m.Kind}:{m.Line}:{m.Name}")),
        "flat_rd:5:a flat_rw:6:b flat_rw:7:d.e forceable:7:d.e module:9:u");
    AssertEq(string.Join("|", found.Blocks.Select(b => $"{b.Section}={b.Text.Trim()}")), "header=extern \"C\" int check(); // `RW stays text");
});

RunTest("command_line_macros_win_over_the_source", () =>
{
    var options = new ParseOptions { Preprocessor = new PreprocessorOptions { Predefines = ["SIZE=20", "SIZE=50", "KEEP=3", "F(x)=x*2"] } };
    var tree = SyntaxTree.FromText("""
        `define SIZE 10
        `define KEEP 3
        `define F(x) x+1
        `define OTHER 1
        `undefineall
        module t; localparam A = `SIZE, B = `F(4), C = `KEEP;
        `ifdef OTHER
          wrong
        `endif
        `undef SIZE
        `define SIZE 7
          localparam D = `SIZE;
        endmodule
        """, "macros.sv", options);
    AssertTrue(!tree.Diagnostics.HasErrors, tree.FormatDiagnostics());
    // The same text again is no conflict.
    AssertEq(tree.Diagnostics.Items.Count(d => d.Code == DiagCode.OverriddenMacro), 2);
    var elaborated = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t", DeclareAllParameters = true });
    AssertTrue(elaborated.Ok, "elaborates");
    AssertEq(string.Join(" ", elaborated.Database.GetFactory(UhdmObjectType.Parameter).Select(p => p.Name + p.GetFieldString("VpiValue"))),
        "AINT:50 BINT:8 CINT:3 DINT:7");
});

RunTest("macros_expand_in_strings_and_keep_their_spaces", () =>
{
    static string Strings(string text, LexerOptions? lexer = null)
    {
        var tree = SyntaxTree.FromText(text, "text.sv", new ParseOptions { Preprocessor = new PreprocessorOptions { LexerOptions = lexer ?? new LexerOptions() } });
        AssertTrue(!tree.Diagnostics.HasErrors, tree.FormatDiagnostics());
        var elaborated = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t" });
        AssertTrue(elaborated.Ok, "elaborates");
        return string.Join("|", elaborated.Database.GetFactory(UhdmObjectType.Constant).Select(c => c.GetFieldString("VpiValue"))
            .Where(v => v.StartsWith("STRING:")).Select(v => v["STRING:".Length..]));
    }
    AssertEq(Strings("""
        `define LS left
        `define A `"x `LS y`"
        `define B(p) `"x `LS p`"
        `define C(p) `"p`"
        `define LINES first\
        second
        `define SPACED one \
         two
        `define SELF `"`SELF`"
        module t; initial begin
          $display(`A); $display(`B(q)); $display(`C(m `LS  n)); $display(`C(`LS `LS)); $display(`C(`LINES)); $display(`C(`SPACED)); $display(`SELF);
          $display(`"alone `LS  `\`"q`\`"`");
        end endmodule
        """), "x left y|x left q|m left  n|left left|first second|one   two|`SELF|alone left  \"q\"");
    const string triple = "module t; initial $display(\"\"\"a \"b\"\nc\"\"\"); endmodule";
    AssertEq(Strings(triple, new LexerOptions { AllowTripleQuotes = true }), "a \"b\"\nc");
    AssertTrue(SyntaxTree.FromText(triple).Diagnostics.HasErrors, "IEEE 1800-2017 has no such strings");
    AssertTrue(SyntaxTree.FromText("module t; initial $display(`\"open); endmodule").Diagnostics.HasErrors, "a string must end");
});

RunTest("a_primitive_may_be_the_top_beside_modules", () =>
{
    var tree = SyntaxTree.FromText("""
        primitive p(output o, input i); table 1 : 0; 0 : 1; endtable endprimitive
        module t; initial $stop; endmodule
        """, "udp.sv");
    var chosen = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "p" });
    AssertTrue(chosen.Ok, "elaborates");
    AssertEq(chosen.Database.GetFactory(UhdmObjectType.ModuleInst).Single(m => m.GetFieldBool("VpiTopModule")).Name, "p");
    AssertTrue(!UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "q" }).Ok, "an unknown top is still an error");
});

RunTest("selects_in_later_instances_use_the_declared_dimensions", () =>
{
    static string Lowered(string instances)
    {
        var db = ElabOk("""
            module data; logic [3:0][7:0] p; logic [7:0] m[2][3]; endmodule
            module user; int i; wire [7:0] a = t.d.p[2], b = $root.t.d.m[1][i]; wire [3:0] c = t.d.p[i][3:0]; endmodule
            """ + "\nmodule t; " + instances + " endmodule", "later.sv");
        return string.Join("|", db.GetFactory(UhdmObjectType.ContAssign).Select(a => Describe(a.GetFieldRef("Rhs"))));
        static string Describe(UhdmNode? n) => n is null ? "" : n.ObjectType + ":" + n.Name + n.GetFieldString("VpiValue") + "(" +
            string.Join(",", new[] { "VpiIndex", "Left_range", "Right_range", "Base_expr", "Width_expr" }.Select(f => { try { return Describe(n.GetFieldRef(f)); } catch (Exception) { return ""; } })) + ")";
    }
    AssertEq(Lowered("user u(); data d();"), Lowered("data d(); user u();"));
});

RunTest("records_and_streams_in_later_instances_use_the_declared_types", () =>
{
    static string Lowered(string instances)
    {
        var db = ElabOk("""
            package types; typedef struct packed {logic [3:0][7:0] m; logic [31:0] n;} rec_t; endpackage
            module data; types::rec_t s, k[3]; logic [7:0] c; logic [7:0] u[2]; endmodule
            module user; int i; wire [7:0] a = t.d.s.m[i], b = t.d.k[1].m[i]; wire [2:0] e = $root.t.d.k[i].m[2][i +: 3];
              wire [7:0] f = {<<4{t.d.c}}, g = {<<4{t.d.u[1]}}, h = {<<{t.d.s.m[i][3:0], t.d.c[i +: 4]}}; endmodule
            """ + "\nmodule t; " + instances + " endmodule", "later.sv");
        return string.Join("|", db.GetFactory(UhdmObjectType.ContAssign).Select(a => Describe(a.GetFieldRef("Rhs"))));
        static string Describe(UhdmNode? n) => n is null ? "" : n.ObjectType + ":" + n.Name + n.GetFieldString("VpiValue") + "(" +
            string.Join(",", new[] { "VpiIndex", "Left_range", "Right_range", "Base_expr", "Width_expr" }.Select(f => { try { return Describe(n.GetFieldRef(f)); } catch (Exception) { return ""; } })) +
            string.Concat(new[] { "Path_elems", "Operands" }.Select(f => { try { return string.Join(",", n.GetFieldList(f).Select(Describe)); } catch (Exception) { return ""; } })) + ")";
    }
    AssertEq(Lowered("user u(); data d();"), Lowered("data d(); user u();"));
});

RunTest("streams_of_expressions_and_records_in_later_instances", () =>
{
    const string design = """
        module user; logic [11:0] y; logic [31:0] w; logic c;
          initial begin
            w = {<<4{t.u.s}}; w = {>>4{t.u.p}}; w = {<<{{y, t.u.y}}}; w = {<<3{t.u.y ^ y}}; w = {<<4{c ? y : ~t.u.y}}; w = {<<byte{$unsigned(t.u.y)}};
            {<<4{t.u.y}} = y; {>>{t.u.s.a, y[3:0]}} = y;
          end
        endmodule
        module sub; typedef struct packed {logic [7:0] a; logic [3:0] b;} s_t; s_t s; s_t [1:0] p; logic [11:0] y; string n; endmodule
        module t; user v(); sub u(); endmodule
        """;
    ElabOk(design, "later_streams.sv");
    foreach (var bad in new[] { "w = {<<4{t.u.n}};", "{<<4{t.u.n}} = w;", "w = {<<4{{y, t.u.n}}};" })
        AssertTrue(UhdmElaborator.Elaborate(SyntaxTree.FromText(design.Replace("initial begin", "initial begin " + bad)), new ElaborationOptions { TopModule = "t" })
            .Database.Errors.Any(e => e.Contains("VFE_STREAM_SLICE")), bad);
});

RunTest("folded_calls_keep_the_enumeration_of_their_function", () =>
{
    var graph = UhdmElaborator.Elaborate(SyntaxTree.FromText("""
        package p; typedef enum logic [1:0] {A = 2'h3, B = 2'h1} e_t; function automatic e_t same(input e_t a); return a; endfunction endpackage
        module t; import p::*; function automatic logic [6:0] plain(input e_t a); return 7'(a) + 100; endfunction
          initial $display("%p %p %p", same(A), p::same(B), plain(B)); endmodule
        """), new ElaborationOptions { TopModule = "t" }).Database;
    AssertEq(0, graph.Errors.Count());
    var labels = graph.GetFactory(UhdmObjectType.Constant)
        .Where(c => c.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.ObjectType == UhdmObjectType.EnumTypespec).Select(c => c.GetFieldString("VpiValue"));
    AssertEq("1 3", string.Join(' ', labels.Select(v => v![(v.IndexOf(':') + 1)..]).Order()));
});

RunTest("elements_of_packed_enumeration_arrays_keep_the_enumeration", () =>
{
    int Labelled(string select)
    {
        var graph = UhdmElaborator.Elaborate(SyntaxTree.FromText($$"""
            module t; typedef enum logic [1:0] {A = 2'h3, B = 2'h1} e_t; typedef e_t [1:0] pair_t; pair_t p, u [2]; pair_t [2:0] q; int i;
              initial $display("%p", {{select}}); endmodule
            """), new ElaborationOptions { TopModule = "t" }).Database;
        AssertEq(0, graph.Errors.Count());
        return graph.GetFactory(UhdmObjectType.PartSelect).Concat(graph.GetFactory(UhdmObjectType.IndexedPartSelect))
            .Count(n => n.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.ObjectType == UhdmObjectType.EnumTypespec);
    }
    foreach (var element in new[] { "p[0]", "p[i]", "u[1][0]", "u[i][i]", "q[2][1]", "q[i][0]" }) AssertEq(1, Labelled(element));
    foreach (var other in new[] { "p[1:0]", "q[1]", "q[i]", "u[1]" }) AssertEq(0, Labelled(other));
});

RunTest("parts_named_through_clocking_blocks_have_the_dimensions_of_the_variable", () =>
{
    // The low bits of the element, and the index into the flattened array.
    void Expect(string path, string part, long low, long high)
    {
        var graph = UhdmElaborator.Elaborate(SyntaxTree.FromText($$"""
            interface bus(input logic clk); logic [2:0][3:0] p; logic [7:0] d[2][3]; clocking cb @(posedge clk); output p, d; endclocking endinterface
            module t; logic clk; logic [2:0][3:0] p; logic [7:0] d[2][3]; clocking cb @(posedge clk); output p, d; endclocking
              virtual bus v; class C; virtual bus b; endclass C c; bus i(clk);
              initial {{path}}.{{part}} <= 1; endmodule
            """), new ElaborationOptions { TopModule = "t" }).Database;
        AssertEq(0, graph.Errors.Count());
        var target = graph.GetFactory(UhdmObjectType.Assignment).Select(a => a.GetFieldRef("Lhs")!).Single();
        AssertEq(UhdmObjectType.HierPath, target.GetFieldRef("Actual_group")!.ObjectType);
        AssertEq($"UINT:{low}", target.GetFieldRef(target.ObjectType == UhdmObjectType.PartSelect ? "Right_range" : "VpiIndex")!.GetFieldString("VpiValue"));
        if (target.ObjectType == UhdmObjectType.PartSelect) AssertEq($"UINT:{high}", target.GetFieldRef("Left_range")!.GetFieldString("VpiValue"));
    }
    foreach (var path in new[] { "cb", "i.cb", "v.cb", "c.b.cb" })
    {
        Expect(path, "p[1]", 4, 7);
        Expect(path, "d[1][2]", 5, 5);
    }
});

RunTest("streamed_parts_may_start_anywhere", () =>
    ElabOk("module t; logic [3:0][2:0][4:0] p; int i; wire [7:0] a = {<<{p[i][1][i +: 3]}}, b = {<<{p[1][i +: 2]}}; endmodule", "parts.sv"));

RunTest("choices_have_the_width_of_the_side_not_taken", () =>
{
    var db = ElabOk("""
        module t;
          typedef struct packed {logic [2:0] x; logic [1:0][11:0] rows;} rec_t; typedef union packed {rec_t r; logic [26:0] bits;} both_t;
          rec_t r; both_t u; rec_t [3:0] many; logic [2:0][4:0] rows; int i;
          wire [1:0] a = $signed(0 ? r : 1'd1), b = $signed(1 ? 1'd1 : u), c = $signed(0 ? many[i] : 1'd1), d = $signed(0 ? rows[i] : 1'd1), e = $signed(0 ? r.rows[i] : 1'd1);
          if ($bits(type(many[1])) != 27 || $bits(type(rows[1])) != 5 || $bits(type(rows[1:0])) != 10 || $bits(type(rows[1][2])) != 1) $error("width of an element");
        endmodule
        """, "sides.sv");
    foreach (var rhs in db.GetFactory(UhdmObjectType.ContAssign).Select(a => a.GetFieldRef("Rhs")))
        AssertTrue(rhs is not { ObjectType: UhdmObjectType.Constant } || rhs.GetFieldString("VpiValue")!.EndsWith(":1", StringComparison.Ordinal),
            "a narrow constant would be extended with its sign: " + rhs?.GetFieldString("VpiValue") + " size " + rhs?.GetFieldInt("VpiSize"));
});

RunTest("specify_parameters_are_local_parameters", () =>
{
    var db = ElabOk("""
        module t; specparam [3:0] W = 21; specparam R = 2.5;
          specify specparam tR = 1:2:3, PATHPULSE$ = (4, 5); endspecify
          logic [W-1:0] v; logic [tR+PATHPULSE$-1:0] x; real r = R;
        endmodule
        """, "spec.sv");
    var widths = db.GetFactory(UhdmObjectType.LogicVar).Concat(db.GetFactory(UhdmObjectType.LogicNet)).ToDictionary(v => v.Name, v => v.GetFieldInt("VpiSize"));
    AssertEq(widths["v"], 5L);
    AssertEq(widths["x"], 6L);
});

RunTest("directives_of_other_tools_are_skipped", () =>
{
    var tree = SyntaxTree.FromText("""
        `suppress_faults
        `uselib dir=/a/b libext=.v
        `accelerate
        `define inline 8
        module t; localparam A = `inline; `remove_gatenames
        endmodule
        `verilog
        """, "xl.sv");
    AssertTrue(tree.Diagnostics.Count == 0, tree.FormatDiagnostics());
    AssertTrue(SyntaxTree.FromText("`supress_faults\nmodule t; endmodule").Diagnostics.HasErrors, "an unknown name is still an error");
});

RunTest("macros_expand_inside_a_timescale_directive", () =>
{
    var tree = SyntaxTree.FromText("""
        `define UNIT 1us
        `define PRECISION 10 ns
        `timescale `UNIT / `PRECISION
        module t; localparam real R = 1.23456us; endmodule
        """, "scale.sv");
    static string Value(SyntaxTree tree, bool unrounded)
    {
        var elaborated = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t", UnroundedTimeLiterals = unrounded });
        AssertTrue(elaborated.Ok, "elaborates");
        return elaborated.Database.GetFactory(UhdmObjectType.Constant).Select(c => c.GetFieldString("VpiValue")).First(v => v.StartsWith("REAL:"));
    }
    // IEEE 1800-2023 5.8 rounds to the time precision. Verilator keeps every digit.
    AssertEq(Value(tree, false), "REAL:1.23");
    AssertEq(Value(tree, true), "REAL:1.23456");
});

RunTest("time_literals_follow_the_scale_given_for_code_without_one", () =>
{
    static string Values(string source, (int, int)? fallback, (int, int)? forced)
    {
        var elaborated = UhdmElaborator.Elaborate(SyntaxTree.FromText(source, "scale.sv"),
            new ElaborationOptions { TopModule = "t", DefaultTimeScale = fallback, TimeScaleOverride = forced });
        AssertTrue(elaborated.Ok, "elaborates");
        string Attribute(string name) => elaborated.Database.GetFactory(UhdmObjectType.Attribute)
            .FirstOrDefault(a => a.Name == name)?.GetFieldString("VpiValue") ?? "none";
        return elaborated.Database.GetFactory(UhdmObjectType.Constant).Select(c => c.GetFieldString("VpiValue")).First(v => v.StartsWith("REAL:")) +
            " " + Attribute("vfe.timescale.1") + " " + Attribute("vfe.time_literals.1");
    }
    const string plain = "module t; real r; initial r = 20ns; endmodule", scaled = "`timescale 1us/1ns\n" + plain;
    AssertEq(Values(plain, null, null), "REAL:20000 none default");
    AssertEq(Values(plain, (-9, -9), null), "REAL:20 -9/-9 -9/-9");
    AssertEq(Values(scaled, (-9, -9), null), "REAL:0.02 -6/-9 -6/-9");
    AssertEq(Values(scaled, null, (-12, -12)), "REAL:20000 -12/-12 -12/-12");
    AssertEq(Values("module t; timeunit 1us; real r; initial r = 20ns; endmodule", (-9, -9), null), "REAL:0.02 -6/-9 -6/-9");
});

RunTest("all_parameters_and_packages_are_declared_on_request", () =>
{
    var tree = SyntaxTree.FromText("""
        package unused; parameter int DEPTH = 5; endpackage
        module t(input wire [1:0] nets [1:0]); parameter string NAME = "vpi"; endmodule
        """, "all.sv");
    static string Names(SyntaxTree tree, bool all)
    {
        var elaborated = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t", DeclareAllParameters = all });
        AssertTrue(elaborated.Ok, "elaborates");
        return string.Join(" ", elaborated.Database.GetFactory(UhdmObjectType.Parameter).Select(p => p.Name).Distinct().Order(StringComparer.Ordinal))
            + (elaborated.Database.GetFactory(UhdmObjectType.Attribute).Any(a => a.Name == "vfe.net.1") ? " net" : "");
    }
    AssertEq(Names(tree, true), "DEPTH NAME net");
    AssertTrue(!Names(tree, false).Contains("DEPTH") && !Names(tree, false).Contains("net"), "nothing is added unless asked for");
});

RunTest("last_argument_takes_a_format_and_its_values", () =>
{
    const string marked = "/*verilator sformat*/";
    static SyntaxTree Source(string mark, string call) => SyntaxTree.FromText($$"""
        import "DPI-C" context function void note(input int level, input string text {{mark}});
        module t; int a; initial {{call}}; endmodule
        """, "format.sv");
    static string Text(SyntaxTree tree, params (string, string)[] asked)
    {
        var elaborated = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t", FormatArguments = asked.ToHashSet() });
        if (!elaborated.Ok) return string.Join("|", elaborated.Errors);
        var call = elaborated.Database.GetFactory(UhdmObjectType.TaskCall).Concat(elaborated.Database.GetFactory(UhdmObjectType.FuncCall)).Single();
        var last = call.GetFieldList("Tf_call_args")[^1];
        return $"{call.GetFieldList("Tf_call_args").Count}:{last.Name}:{last.GetFieldList("Tf_call_args").Count}";
    }
    AssertEq(Text(Source(marked, "note(1, \"%d %m %x\", a, a)")), "2:$sformatf:3");
    AssertEq(Text(Source(marked, "note(1, \"%m\")")), "2:$sformatf:1");
    AssertEq(Text(Source("", "note(1, \"%m\")"), ("note", "text")), "2:$sformatf:1");
    AssertEq(Text(Source("", "note(1, \"%m\")"), ("note", "level")), "2::0");
    AssertTrue(Text(Source("/* sformat */", "note(1, \"%d\", a)")).Contains("too many arguments"), "only the marked formal takes more");
});

RunTest("begin_keywords_accepts_verilog_ams", () =>
{
    var tree = SyntaxTree.FromText("""
        `begin_keywords "1800+VAMS"
        module t(in, out); input in; wreal in; output out; wreal out; assign out = in + 0.5; endmodule
        `end_keywords
        """, "ams.sv");
    AssertTrue(tree.Diagnostics.Count == 0, "no diagnostics");
    AssertTrue(UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "t" }).Ok, "elaborates");
});

RunTest("shortreal_as_real_is_opt_in", () =>
{
    static UhdmObjectType VariableType(bool asReal)
    {
        var options = new ParseOptions
        {
            Preprocessor = new PreprocessorOptions { LexerOptions = new LexerOptions { ShortrealAsReal = asReal } }
        };
        var tree = SyntaxTree.FromText("module t; shortreal x; real y; initial x = $bitstoshortreal($shortrealtobits(1.414)); endmodule", "shortreal.sv", options);
        AssertTrue(tree.Root.ToSourceString().Contains("shortreal x"), "source text is kept");
        var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "t" });
        AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "shortreal");
        var calls = db!.GetFactory(UhdmObjectType.SysFuncCall).Select(c => c.Name).ToList();
        AssertTrue(calls.Contains(asReal ? "$bitstoreal" : "$bitstoshortreal") && calls.Contains(asReal ? "$realtobits" : "$shortrealtobits"),
            string.Join(' ', calls));
        return db.GetFactory(UhdmObjectType.ShortRealVar).Any(v => v.Name == "x") ? UhdmObjectType.ShortRealVar : UhdmObjectType.RealVar;
    }
    AssertTrue(VariableType(false) == UhdmObjectType.ShortRealVar, "32 bits by default");
    AssertTrue(VariableType(true) == UhdmObjectType.RealVar, "64 bits on request");
});

RunTest("sequence_row_queries_read_the_row", () =>
{
    const string src = """
        module t;
          int rows[2][];
          int s, l, i, d;
          initial begin
            s = $size(rows[1]);
            l = $left(rows[0]);
            i = $increment(rows[0]);
            d = $dimensions(rows[0]);
          end
        endmodule
        """;
    var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src, "rowq.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "rowq");
    AssertTrue(db!.GetFactory(UhdmObjectType.MethodFuncCall).Count(c => c.Name == "size") == 1, "$size reads the row at run time");
    var values = db.GetFactory(UhdmObjectType.Assignment).Select(a => a.GetFieldRef("Rhs")?.GetFieldString("VpiValue")).Where(v => v is { Length: > 0 }).ToList();
    AssertTrue(values.SequenceEqual(["INT:0", "INT:-1", "INT:2"]), string.Join(' ', values));
});

RunTest("anonymous_program_and_modport_instance_array", () =>
{
    var rt = ElabOk("program; function int f(int i); return i + 1; endfunction class c; static int n = 10; endclass endprogram\nmodule t; int a; initial begin a = f(2); a = c::n; end endmodule", "anonymous.sv");
    AssertTrue(rt.GetFactory(UhdmObjectType.Function).Any(x => x.Name == "f"), "f is declared in the unit");
    ElabOk("""
        interface b; logic [7:0] w; endinterface
        interface c; b ch[2](); modport m(input .w0(ch[0].w), input .w1(ch[1].w)); endinterface
        module u(c.m p, output logic [7:0] q); assign q = p.w0 + p.w1; endmodule
        module t; c i(); logic [7:0] q; u x(i, q); endmodule
        """, "modport_array.sv");
});

RunTest("lint_reports_verilator_warning_codes", () =>
{
    static string Lint(string src, bool noTiming = false) => string.Join("\n",
        UhdmElaborator.Elaborate([SyntaxTree.FromText(src, "l.sv")], new ElaborationOptions { TopModule = "t", Lint = true, NoTiming = noTiming })
            .Errors.Select(x => x[..x.IndexOf(": ", x.IndexOf("l.sv", StringComparison.Ordinal), StringComparison.Ordinal)]));
    AssertEq(Lint("function int f; int n = 0; return n; endfunction\nmodule t;\nfunction int g(); \nint n = 0; return n; endfunction\nendmodule"),
        "%Warning-IMPLICITSTATIC: l.sv:1\n%Warning-IMPLICITSTATIC: l.sv:3");
    AssertEq(Lint("module automatic t; function int f(); int n = 0; return n; endfunction endmodule"), "");
    AssertEq(Lint("module t; function automatic int f(); int n = 0; return n; endfunction\nfunction int g(); static int n = 0; int m; return n; endfunction endmodule"), "");
    AssertEq(Lint("module t(input a);\nwire [1:0] x = {x[0], a};\nendmodule"), "%Warning-UNOPTFLAT: l.sv:2");
    AssertEq(Lint("module u(input i, output o); assign o = !i; endmodule\nmodule t;\nwire a, b;\nu x(a, b); u y(b, a); endmodule"), "%Warning-UNOPTFLAT: l.sv:3");
    AssertEq(Lint("module t(input a); wire x = a, y = x; assign #1 z = !z; wire z; endmodule"), "");
    AssertEq(Lint("module t(input a);\n// verilator lint_off UNOPTFLAT\nwire x = !x;\n// verilator lint_on UNOPTFLAT\nwire y = !y; endmodule"), "%Warning-UNOPTFLAT: l.sv:5");
    const string delays = "module t; logic a;\ninitial #1 a = 1;\nwire b;\nassign #2 b = a;\ninitial a = #1 0;\nendmodule";
    AssertEq(Lint(delays), "");
    AssertEq(Lint(delays, noTiming: true), "%Warning-STMTDLY: l.sv:2\n%Warning-ASSIGNDLY: l.sv:4\n%Warning-ASSIGNDLY: l.sv:5");
});

RunTest("extern_interface_method_body_in_a_module", () =>
{
    const string head = "interface i; extern function int f(input int a); modport e(export f); modport u(import f); endinterface\n";
    const string user = "module c(i.u p); int v; initial v = p.f(3); endmodule module t; i x(); c y(x); m z(x); endmodule\n";
    var rt = ElabOk(head + "module m(i.e p); int base = 1; function int p.f(input int a); f = a + base; endfunction endmodule\n" + user, "exported.sv");
    var body = rt.GetFactory(UhdmObjectType.Function).Single(x => x.Name == "f" && x.GetFieldRef("Stmt") != null);
    AssertEq(body.Parent!.DefName, "work@m", "the body belongs to the exporting module");
    AssertTrue(rt.GetFactory(UhdmObjectType.FuncCall).Any(x => ReferenceEquals(x.GetFieldRef("Function"), body)), "the importing module calls that body");
    foreach (string bad in (string[])["function int p.g(input int a); return a; endfunction", "function int p.f(input int b); return b; endfunction",
        "function int p.f(input int a); return a; endfunction function int p.f(input int a); return a; endfunction"])
        AssertTrue(UhdmElaborator.Elaborate(SyntaxTree.FromText(head + $"module m(i.e p); {bad} endmodule\n" + user, "exported.sv"),
            new ElaborationOptions { TopModule = "t" }).Errors.Any(x => x.StartsWith("VFE_EXTERN_METHOD exported.sv:2", StringComparison.Ordinal)), bad);
});

RunTest("tristate_net_array_is_a_vector_when_only_elements_are_used", () =>
{
    static bool Packed(string declaration, string use) =>
        ElabOk($"module p(inout a); endmodule module t; {declaration}; {use} endmodule", "nets.sv").GetFactory(UhdmObjectType.LogicNet).Any(x => x.Name == "n");
    AssertTrue(Packed("tri n[3:0]", "p x(n[1]);"), "elements only");
    AssertTrue(Packed("wand logic [1:0] n[2]", "assign n[1][0] = 0;"), "elements of vectors");
    AssertTrue(!Packed("tri n[3:0]", "int s = $size(n); p x(n[1]);"), "whole array used");
    AssertTrue(!Packed("tri n[3:0]", "wire m[1:0]; assign m = n[1:0];"), "slice used");
    AssertTrue(!Packed("wire n[3:0]", "p x(n[1]);"), "plain wire");
});

RunTest("force_with_a_variable_select_is_refused", () =>
{
    static string[] Errors(string body) => [.. UhdmElaborator.Elaborate(SyntaxTree.FromText(
        $"module t #(parameter P = 1) (input int port); int i; logic a[4]; logic [7:0] v, w; for (genvar g = 0; g < 2; g++) initial force w[g] = 1;\ninitial begin {body} end endmodule\n", "force.sv"),
        new ElaborationOptions { TopModule = "t" }).Errors];
    foreach (string bad in (string[])["force v[i] = 1;", "release v[i];", "force v[i+:2] = 1;", "force a[i] = 1;", "force {v[0], v[i]} = 1;", "force v[$random] = 1;", "force v[port] = 1;"])
    {
        string error = Errors(bad).Single();
        AssertTrue(error.StartsWith("VFE_FORCE_SELECT force.sv:2 ", StringComparison.Ordinal), bad + ": " + error);
    }
    AssertEq(Errors("force v[P] = i; force v[P+:2] = 1; force a[P] = 1; force {v[0], v[P+1]} = 1; release v[7:4];").Length, 0, "constant selects");
});

RunTest("disable_reaches_blocks_that_are_elaborated_later", () =>
{
    const string design = "task stop; disable t.init.pair; endtask module t; for (genvar g = 0; g < 2; g++) begin : gen initial begin : run #5; end end\n" +
        "initial begin : init fork : pair stop(); join disable t.gen[1].run; disable gen[0].run; end endmodule\n";
    var rt = ElabOk(design, "disable.sv");
    var targets = rt.GetFactory(UhdmObjectType.Disable).Select(x => x.GetFieldRef("VpiExpr")?.GetFieldRef("Actual_group")).ToArray();
    AssertEq(targets.Length, 3);
    AssertTrue(targets.All(x => x is not null) && targets.Distinct().Count() == 3, "each disable names its own block");
    AssertTrue(UhdmElaborator.Elaborate(SyntaxTree.FromText(design.Replace("gen[1]", "gen[2]"), "disable.sv"), new ElaborationOptions { TopModule = "t" })
        .Errors.Single().StartsWith("VFE_UNRESOLVED_DISABLE disable.sv:2 ", StringComparison.Ordinal), "an iteration that does not exist");
});

RunTest("one_file_compiled_into_several_libraries", () =>
{
    const string cells = "module m; endmodule";
    var res = UhdmElaborator.ElaborateResult(
        [SyntaxTree.FromText(cells, "cells.sv"), SyntaxTree.FromText(cells, "cells.sv"), SyntaxTree.FromText(cells, "cells.sv"),
         SyntaxTree.FromText("module t; m a(); m b(); endmodule config c; design t; default liblist liba libb; instance t.b liblist libc; endconfig", "top.sv")],
        new ElaborationOptions { TopModule = "c", UnitLibraries = ["libb", "liba", "libc", null] });
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "libraries");
    AssertEq(string.Join(' ', db!.GetFactory(UhdmObjectType.ModuleInst).Where(x => x.Name is "a" or "b").Select(x => x.DefName).Distinct()), "liba@m libc@m");
});

RunTest("severity_tasks_outside_procedures_are_reported", () =>
{
    const string design = "module p #(parameter int A = 3); $info(\"%m a=%0d\", A);\nif (A > 3) $warning(\"big\"); initial $info(\"run\"); endmodule\n" +
        "module t; p u(); p #(4) v(); endmodule";
    var db = UhdmElaborator.Elaborate(SyntaxTree.FromText(design, "info.sv"), new ElaborationOptions { TopModule = "t" }).ToResult();
    AssertTrue(db.TryGetValue(out var graph, out var err), err?.Message ?? "severity");
    AssertEq(string.Join('\n', graph!.ElaborationMessages), "-Info: info.sv:1: t.u: t.u a=3\n-Info: info.sv:1: t.v: t.v a=4\n%Warning: info.sv:2: t.v.genblk1: big");
});

RunTest("inline_constraint_of_literals_restricts_nothing", () =>
{
    static string[] Errors(string with) => [.. UhdmElaborator.Elaborate(SyntaxTree.FromText(
        $"class c; rand int x; function int own(); return randomize() with {{1;}}; endfunction endclass module t; c o; int ok; initial begin ok = o.randomize() with {{{with}}}; void'(o.randomize() with {{{with}}}); end endmodule", "with.sv"),
        new ElaborationOptions { TopModule = "t" }).Errors];
    foreach (string good in (string[])["", "1 == 1;", "1; x > 3;", "2 > 1; x == 5;"])
        AssertEq(string.Join(' ', Errors(good)), "", good);
});

RunTest("countdrivers_has_scalar_result_without_running_query", () =>
{
    var rt = ElabOk("""
        module t;
          tri [7:0] nets;
          integer forced, active;
          logic [$bits($countdrivers(nets[5], forced, active))-1:0] result;
          initial result = $countdrivers(nets[2], , active);
        endmodule
        """, "drivers.sv");
    var args = rt.GetFactory(UhdmObjectType.SysFuncCall).Single(c => c.Name == "$countdrivers").GetFieldList("Tf_call_args");
    AssertTrue(args.Count == 3 && args[1].GetFieldInt("VpiOpType") == UhdmVpi.VpiNullOp, "missing force slot");
    AssertEq(rt.GetFactory(UhdmObjectType.LogicVar).Single(x => x.Name == "result").GetFieldInt("VpiSize"), 1);
});

RunTest("icarus_real_pairs_and_type_queries", () =>
{
    var rt = ElabOk("""
        module t;
          localparam int A = $rtoi($min(-3, 5) / 2 * -10), B = $rtoi($max(-9,3.75) * 4);
          localparam int C = $sizeof(14'h1) + $is_signed(-1);
          logic signed [12:0] word;
          localparam int D = $sizeof(word) + $is_signed(word) + $is_signed(1.0);
          logic [$bits($simtime)-1:0] v;
        endmodule
        """, "pairs.sv");
    foreach (string name in new[] { "A", "B", "C", "D" })
        AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == name).GetFieldString("VpiValue"), "INT:15", name);
    AssertEq(rt.GetFactory(UhdmObjectType.LogicVar).Single(x => x.Name == "v").GetFieldInt("VpiSize"), 64);
});

RunTest("abs_extension_converts_to_real_before_folding", () =>
{
    var rt = ElabOk("""
        module t;
          localparam int A = $rtoi($abs(-3.75) * 4), B = $rtoi(($abs(-3) / 2) * 10);
          logic [int'($abs(-8.0))-1:0] v;
        endmodule
        """, "abs.sv");
    foreach (string name in new[] { "A", "B" })
        AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == name).GetFieldString("VpiValue"), "INT:15", name);
    AssertEq(rt.GetFactory(UhdmObjectType.LogicVar).Single(x => x.Name == "v").GetFieldInt("VpiSize"), 8);
});

RunTest("constant_real_functions_and_casts_in_dimensions", () =>
{
    var rt = ElabOk("""
        module t;
          localparam int A = int'($log10(1000)), B = int'($pow(2, 3)), C = $rtoi(8.9), D = int'(7.6), E = int'($hypot(3, 4)), F = int'($atan2(0, 1));
          logic [int'($pow(2, 3))-1:0] v;
        endmodule
        """, "real.sv");
    foreach (var (name, value) in new[] { ("A", 3L), ("B", 8L), ("C", 8L), ("D", 8L), ("E", 5L), ("F", 0L) })
        AssertEq(rt.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == name).GetFieldString("VpiValue"), "INT:" + value, name);
    AssertEq(rt.GetFactory(UhdmObjectType.LogicVar).Single(x => x.Name == "v").GetFieldInt("VpiSize"), 8);
});

RunTest("protected_names_keep_numbered_unnamed_blocks", () =>
{
    var res = UhdmElaborator.Elaborate(SyntaxTree.FromText("module top; initial begin int secret_count; secret_count = 1; end endmodule", "hidden.sv"),
        new ElaborationOptions { TopModule = "top" }).ToResult();
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "protected");
    string path = Path.Combine(Path.GetTempPath(), "vfe_protected_" + Guid.NewGuid().ToString("N") + ".uhdm");
    try
    {
        AssertTrue(!db!.TrySaveProtected(path, "demo-key").IsError, "saved");
        var names = UhdmDatabase.Load(File.ReadAllBytes(path));
        AssertEq(names.GetFactory(UhdmObjectType.Attribute).Single(x => x.Name == "vfe.unnamed_block.1").GetFieldString("VpiValue"), "unnamedblk1");
        AssertTrue(names.GetFactory(UhdmObjectType.IntVar).All(x => x.Name != "secret_count"), "names from the source are hidden");
    }
    finally { File.Delete(path); }
});

RunTest("protected_names_cover_members_calls_and_notes", () =>
{
    var db = ElabOk("""
        virtual class secret_base;
          local int secret_a = 1; protected int secret_b = 2; int secret_q[$]; int secret_map[string];
          pure virtual function int secret_f();
          static protected task secret_s; endtask
          virtual task secret_t; secret_s(); secret_q.push_back(secret_a); secret_map["key"] = secret_q.size(); endtask : secret_t
        endclass
        class secret_next extends secret_base; virtual function int secret_f(); return super.secret_b + this.secret_b; endfunction endclass
        module t; (* secret_note = "secret_text" *) logic secret_v; localparam secret_d = 3; secret_next secret_o;
          initial begin secret_o = new; #secret_d secret_o.secret_t(); #2.5 $display("%0d", secret_o.secret_f()); end
        endmodule
        """, "secret.sv");
    byte[] bytes = db.ToIdentifierProtectedBytes("demo-key");
    AssertTrue(!System.Text.Encoding.Latin1.GetString(bytes).Contains("secret"), "no name of the source is left");
    var graph = UhdmDatabase.Load(bytes);
    AssertTrue(graph.GetFactory(UhdmObjectType.MethodTaskCall).Concat(graph.GetFactory(UhdmObjectType.MethodFuncCall))
        .Select(x => x.Name).ToHashSet().IsSupersetOf(["push_back", "size"]), "names of the language stay");
});

RunTest("protected_names_keep_general_constraints", () =>
{
    var res = UhdmElaborator.Elaborate(SyntaxTree.FromText("""
        class secret_rules; rand int x, y; constraint c { x dist {1 := 1, 5 := 3}; x < y; y < 9; } endclass
        module top; secret_rules r = new; initial if (!r.randomize() with { y > x + 1; }) $stop; endmodule
        """, "hidden.sv"), new ElaborationOptions { TopModule = "top" }).ToResult();
    AssertTrue(res.TryGetValue(out var db, out var err), err?.Message ?? "protected");
    string path = Path.Combine(Path.GetTempPath(), "vfe_protected_" + Guid.NewGuid().ToString("N") + ".uhdm");
    try
    {
        AssertTrue(!db!.TrySaveProtected(path, "demo-key").IsError, "saved");
        var names = UhdmDatabase.Load(File.ReadAllBytes(path));
        AssertTrue(names.GetFactory(UhdmObjectType.Attribute).Any(x => x.Name == "vfe.general_draw.1"), "marker");
        AssertTrue(names.GetFactory(UhdmObjectType.ClassDefn).All(x => x.Name != "secret_rules"), "names from the source are hidden");
    }
    finally { File.Delete(path); }
});

RunTest("package_export_may_precede_its_function", () =>
{
    var rt = ElabOk("""
        package p; export "DPI-C" c_name = function f; function void f(int a); $display(a); endfunction endpackage
        module t; import p::*; initial f(1); endmodule
        """, "export.sv");
    var function = rt.GetFactory(UhdmObjectType.Function).Single(f => f.Name == "f");
    AssertEq(function.GetFieldString("VpiDPICIdentifier"), "c_name");
    AssertEq(function.GetFieldList("Attributes").Count(a => a.Name == "vfe.dpi_export.1"), 1);
});

RunTest("methods_hide_package_functions", () =>
{
    var rt = ElabOk("""
        package p;
          function int en(int a); return 0; endfunction
          function void rep(int a); endfunction
          function void bare(); endfunction
          class b; function int en(int a); return a; endfunction function void rep(int a); endfunction function void bare(); endfunction endclass
        endpackage
        package q; import p::*; class d extends b; int x; function void go(); x = en(1); rep(1); bare; endfunction endclass endpackage
        module t; import p::*; import q::*; d o; int y; initial begin o = new; o.go(); y = en(1); rep(2); end endmodule
        """, "hide.sv");
    var calls = rt.GetFactory(UhdmObjectType.FuncCall).Where(c => c.LineNo == 7).ToArray();
    AssertEq(string.Join(' ', calls.Select(c => c.Name).Order(StringComparer.Ordinal)), "bare en rep");
    AssertTrue(calls.All(c => c.GetFieldRef("Function")?.Parent is { ObjectType: UhdmObjectType.ClassDefn, Name: "p::b" or "b" }), "each call reaches the method");
    AssertTrue(rt.GetFactory(UhdmObjectType.TaskCall).Any(c => c.Name == "rep" && c.LineNo == 8), "outside the class the package function is called");
});

RunTest("default_argument_of_another_object_is_marked", () =>
{
    var rt = ElabOk("""
        class c; int k = 3; function int d(); return k; endfunction function int f(int a = d(), int b = k, int e = 4); return a + b + e; endfunction
          function int own(); return f(); endfunction endclass
        module t; c o; int x; initial begin o = new; x = o.f(); x = o.f(1, .e(2)); end endmodule
        """, "defaults.sv");
    static string Kinds(UhdmNode call) => string.Join(' ', call.GetFieldList("Tf_call_args").Select(a => a.Name == "vfe.default_argument.1" ? "marker" : a.ObjectType.ToString()));
    AssertEq(string.Join(" | ", rt.GetFactory(UhdmObjectType.MethodFuncCall).Where(c => c.Name == "f").Select(Kinds)), "marker marker Constant | Constant marker Constant");
    AssertTrue(!rt.GetFactory(UhdmObjectType.FuncCall).Any(c => c.Name == "f" && Kinds(c).Contains("marker", StringComparison.Ordinal)), "the caller's own object needs no marker");
});

RunTest("default_argument_carries_the_formals_it_names", () =>
{
    var rt = ElabOk("""
        module t; int x, y; function automatic int f(int a, int b = a + 1, int c = b, int d = 7); return a + b + c + d; endfunction
          initial begin x = f(4); x = f(y, 2); end endmodule
        """, "formals.sv");
    static string[] Errors(string text) => [.. UhdmElaborator.Elaborate(SyntaxTree.FromText(text, "formals.sv"), new ElaborationOptions { TopModule = "t" }).Errors];
    static string Show(UhdmNode a) => a.Name == "vfe.default_argument.1" ? $"[{string.Join(' ', a.GetFieldList("Tf_call_args").Select(Show))}]"
        : a.ObjectType == UhdmObjectType.RefObj ? a.Name : a.ObjectType.ToString();
    AssertEq(string.Join(" | ", rt.GetFactory(UhdmObjectType.FuncCall).Where(c => c.Name == "f").Select(c => string.Join(' ', c.GetFieldList("Tf_call_args").Select(Show)))),
        "Constant [a Constant] [b [a Constant]] Constant | y Constant [b Constant] Constant");
    var calls = ElabOk("""
        module t;
          int x, count;
          function automatic int g(); return count++; endfunction
          function automatic int f(int a, int b = a + 1); return b; endfunction
          class C; int bias; function int m(int a, int b = a + bias); return b; endfunction endclass
          C c; initial begin c = new; x = f(g()); x = c.m(count++); end
        endmodule
        """, "calls.sv");
    var markers = calls.GetFactory(UhdmObjectType.SysFuncCall).Where(c => c.Name == "vfe.call_default.1").ToArray();
    AssertEq(markers.Length, 2, "function and method bindings");
    foreach (var marker in markers)
        AssertTrue(ReferenceEquals(marker.GetFieldList("Tf_call_args")[1], marker.Parent!.GetFieldList("Tf_call_args")[0]), "share the original expression");
    AssertTrue(Errors("""
        module t; int x; function automatic int f(int a = b, int b = 2); return a + b; endfunction initial x = f(); endmodule
        """).Any(e => e.Contains("does not come before it", StringComparison.Ordinal)), "a default cannot use a later formal");
});

RunTest("class_library_forms_elaborate", () =>
{
    ElabOk("""
        package p;
          typedef class late;
          virtual class shape; pure virtual function int area(); pure virtual protected function int hidden(); endclass
          class pool #(type KEY = int, type T = int);
            typedef pool#(KEY, T) this_type; typedef T list_t[$];
            T items[KEY]; list_t groups[string]; static this_type inst;
            static function this_type get(); if (inst == null) inst = new; return inst; endfunction
            function int total(); total = 0; foreach (this.items[k]) total++; endfunction
            function list_t all(); foreach (items[k]) all.push_back(items[k]); endfunction
          endclass
          class wrap #(type BASE = shape) extends BASE; int extra; function int area(); return extra; endfunction protected function int hidden(); return 1; endfunction endclass
          class user; pool#(string, late) p = pool#(string, late)::get(); late l;
            function int count(ref int map[string]); return map.size(); endfunction
            function void walk(late at); if (at != null) walk(at.next); endfunction endclass
          class late; late next; int map[string]; endclass
        endpackage
        module t; import p::*; user u; wrap#() w; int n; initial begin u = new; w = new; w.extra = 2; n = u.p.total() + w.area(); u.walk(u.l); end endmodule
        """, "library.sv");
});

RunTest("unsolvable_constraints_are_refused_where_the_design_draws", () =>
{
    const string body = "class c; rand bit [7:0] q[]; constraint r { foreach (q[i]) if (i > 0) q[i] % 3 == q[i - 1] % 5; disable soft q; } endclass ";
    static string[] Errors(string text) => [.. UhdmElaborator.Elaborate(SyntaxTree.FromText(text, "rules.sv"), new ElaborationOptions { TopModule = "t" }).Errors];
    AssertEq(string.Join(' ', Errors("package p; " + body + "function int f(); c o; o = new; return o.randomize(); endfunction endpackage module t; import p::*; c o; initial o = new; endmodule")), "");
    AssertTrue(Errors("package p; " + body + "endpackage module t; import p::*; c o; initial begin o = new; void'(o.randomize()); end endmodule").Length > 0, "drawn by the design");
    AssertTrue(Errors(body + "module t; c o; initial begin o = new; void'(o.randomize()); end endmodule").Length > 0, "drawn outside a package");
});

RunTest("nested_array_queries_describe_the_selected_dimension", () =>
{
    var rt = ElabOk("""
        module t; int f[0:65536][$], m[string][$], d[$][$]; logic [7:0] r[$][3:1][]; logic [7:0][3:0] p[][]; int x;
          initial begin x = $size(f); x = $left(r, 2); x = $right(r[0]); x = $dimensions(r); x = $size(r, 4); x = $size(d); x = $size(m["a"]); x = $dimensions(p); end endmodule
        """, "queries.sv");
    var rights = rt.GetFactory(UhdmObjectType.Assignment).Where(a => a.LineNo == 2).Select(a => a.GetFieldRef("Rhs")!).ToArray();
    AssertEq(string.Join(' ', rights.Select(n => n.ObjectType == UhdmObjectType.Constant ? n.GetFieldString("VpiValue").Split(':')[^1] : n.GetFieldList("Tf_call_args").Single().Name)), "65537 3 1 4 8 size size 4");
    AssertTrue(UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; int d[$][$]; int x; initial x = $size(d, 2); endmodule", "bad.sv"), new ElaborationOptions { TopModule = "t" }).Errors.Any(), "a row length needs a row");
});

RunTest("class_constants_of_any_type_have_values", () =>
{
    var rt = ElabOk("""
        package p;
          typedef enum {LOW, HIGH} level_e;
          class c; localparam string TAG = {"a", "b"}; localparam level_e L = HIGH; localparam int unsigned N = '1; typedef bit [3:0] w_t; localparam w_t W = 5; endclass
          class d extends c; localparam string M = {"x", TAG, c::TAG}; localparam p::level_e K = p::HIGH; endclass
          class g #(string S = "z"); string s = S; endclass
        endpackage
        module t; import p::*; localparam string Q = {c::TAG, "q"}; g #(c::TAG) o; string s; int n;
          initial begin
            s = d::M;
            s = d::TAG;
            s = Q;
            n = c::N;
            n = c::W + d::K;
          end
        endmodule
        """, "constants.sv");
    string Assigned(int line)
    {
        var value = rt.GetFactory(UhdmObjectType.Assignment).Single(a => a.LineNo == line).GetFieldRef("Rhs")!;
        return (value.GetFieldRef("Actual_group") ?? value).GetFieldString("VpiValue");
    }
    AssertEq(string.Join(' ', Assigned(9), Assigned(10), Assigned(11)), "STRING:xabab STRING:ab STRING:abq");
});

RunTest("methods_return_arrays_of_any_element", () =>
{
    var rt = ElabOk("""
        package p;
          typedef enum {A, B} e_t; typedef struct {int x; string s;} r_t;
          class c #(type T = int); typedef T list_t[$]; T kept; function list_t get(bit one); if (one) return '{kept}; return '{}; endfunction
            function list_t pick(bit one); return one ? '{kept} : '{}; endfunction endclass
        endpackage
        module t; import p::*; c #(chandle) a; c #(e_t) b; c #(real) d; c #(r_t) e; c #(string) f; initial begin a = new; b = new; d = new; e = new; f = new; end endmodule
        """, "results.sv");
    var getters = rt.GetFactory(UhdmObjectType.Function).Where(f => f.Name is "get" or "pick").ToArray();
    AssertTrue(getters.Length >= 10 && getters.All(f => UnwrapTs(f.GetFieldRef("Return")!.GetFieldRef("Typespec")) is { ObjectType: UhdmObjectType.ArrayTypespec }), "each result is a queue");
    foreach (var result in rt.GetFactory(UhdmObjectType.ReturnStmt).Select(r => r.GetFieldRef("VpiCondition")!))
    {
        var values = result.GetFieldInt("VpiOpType") == UhdmVpi.VpiConditionOp ? result.GetFieldList("Operands").Skip(1) : [result];
        AssertTrue(values.All(v => v.ObjectType == UhdmObjectType.Operation && v.GetFieldInt("VpiOpType") == UhdmVpi.VpiAssignmentPatternOp), "a pattern stays a list of elements");
    }
    static UhdmNode? UnwrapTs(UhdmNode? node) => node is { ObjectType: UhdmObjectType.RefTypespec } ? node.GetFieldRef("Actual_typespec") : node;
});

RunTest("process_handles_are_map_keys", () =>
{
    ElabOk("""
        module t; class c; bit running[process]; string names[process];
          task go(); process p = process::self(); running[p] = 1; names[p] = "me"; if (running.exists(p)) running.delete(p); endtask endclass
          c o; initial begin o = new; o.go(); end endmodule
        """, "processes.sv");
});

RunTest("queue_ends_and_inherited_names_in_objects", () =>
{
    ElabOk("""
        package p; virtual class base; typedef enum {NONE, THROW, CAUGHT} action_e; pure virtual function action_e f(int n); endclass endpackage
        package u; import p::*; class d extends base; virtual function action_e f(int n); return n ? CAUGHT : THROW; endfunction endclass endpackage
        module t; import u::*;
          class item; int q[$]; string names[$]; string text; int fixed[4]; int open[]; endclass
          class box; item items[$]; item one; item named[string]; endclass
          box b; int n; string s; d e;
          initial begin
            b = new; e = new; n = b.one.q[$] + b.items[$].q[$-1] + b.named["a"].q[$]; b.items = b.items[1:$]; s = b.items[0].names[$];
            foreach (b.one.text[i]) n = b.one.text[i];
          end
        endmodule
        """, "ends.sv");
    foreach (var member in new[] { "fixed", "open" })
        AssertTrue(UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; class c; int fixed[4]; int open[]; endclass c a[2]; int n; initial n = a[1].{member}[$]; endmodule", "bad.sv"),
            new ElaborationOptions { TopModule = "t" }).Errors.Any(), "only a queue has a last element: " + member);
});

RunTest("illegal_library_calls_stay_refused", () =>
{
    static bool Refused(string text) => UhdmElaborator.Elaborate(SyntaxTree.FromText(text, "bad.sv"), new ElaborationOptions { TopModule = "t" }).Errors.Any();
    AssertTrue(Refused("module t; int q[$]; initial q[0] <= 1; endmodule"), "nonblocking write of a queue element");
    AssertTrue(Refused("module t; int d[]; assign d[0] = 1; endmodule"), "continuous write of a dynamic array element");
    AssertTrue(Refused("module t; class c; int x; endclass c o; assign o.x = 1; endmodule"), "continuous write of a member");
    AssertTrue(!Refused("module t; int q[$], e[$]; logic [3:0] a[2]; initial begin q <= e; a[1] <= 1; end endmodule"), "whole arrays and fixed elements");
    const string pair = "module t; typedef struct {string a, b;} r; r x, q[$]; function void f(r v); endfunction initial ";
    foreach (var use in new[] { "x = {\"a\", \"b\"};", "q.push_back({\"a\", \"b\"});", "f({\"a\", \"b\"});", "q = '{{\"a\", \"b\"}};" })
        AssertTrue(Refused(pair + use + " endmodule"), "a concatenation is not a structure: " + use);
    AssertTrue(!Refused(pair + "begin x = '{\"a\", \"b\"}; q = {q, x}; q.push_back('{\"a\", \"b\"}); end endmodule"), "patterns and queue concatenations");
    AssertTrue(Refused("module t; task tk(); endtask initial if (tk() == 1) $stop; endmodule"), "a task has no value");
    AssertTrue(Refused("module t; class c extends nothing; endclass c o; initial o = new; endmodule"), "unknown base");
    AssertTrue(Refused("module t; class c; function int f(int a); return a; endfunction endclass c o; int x; initial begin o = new; x = o.f(.b(1)); end endmodule"), "unknown formal");
});

RunTest("reductions_choose_generate_branches", () =>
{
    var rt = ElabOk("""
        module t; parameter P = 1; parameter [3:0] N = 4'b0111;
          if (|P) begin : or_yes end else begin : or_no end
          if (~|P) begin : nor_yes end else begin : nor_no end
          if (&N) begin : and_yes end else begin : and_no end
          if (~&N) begin : nand_yes end else begin : nand_no end
          case (^N) 1'b1: begin : odd end default: begin : even end endcase
          if (~^N) begin : xnor_yes end else begin : xnor_no end
        endmodule
        """, "reductions.sv");
    var names = rt.GetFactory(UhdmObjectType.GenScopeArray).Select(g => g.Name).Order(StringComparer.Ordinal);
    AssertEq(string.Join(' ', names), "and_no nand_yes nor_no odd or_yes xnor_no");
});

RunTest("covergroups_become_classes_that_count", () =>
{
    const string group = "covergroup g(int top) with function sample(int v); c: coverpoint v { bins low = {[0:top]}; bins each[] = {[4:5]}; } endgroup g o = new(3); initial o.sample(1);";
    foreach (var text in new[] { $"module t; {group} endmodule", $"interface i; {group} endinterface module t; i u(); endmodule",
                                 $"package p; {group.Split(" g o ")[0]} endpackage module t; p::g o = new(3); initial o.sample(1); endmodule" })
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText(text, "group.sv"), new ElaborationOptions { TopModule = "t" });
        AssertTrue(!result.Errors.Any(), string.Join(' ', result.Errors));
        AssertTrue(!result.Database.ElaborationMessages.Any(m => m.Contains("NOT_COUNTED")), "counted: " + text);
        AssertTrue(result.Database.GetFactory(UhdmObjectType.Function).Any(f => f.Name == "get_inst_coverage"), "has a result: " + text);
    }
});

RunTest("class_covergroups_know_their_object", () =>
{
    const string body = "bit x; covergroup g(int top); c: coverpoint x { bins b = {[0:top]}; } endgroup";
    foreach (var (type, use) in new[] { ($"class k; {body} function new(); g = new(1); endfunction endclass", "k"),
                                        ($"class k #(type T = int, int N = 2); T t; {body} extern function new(); endclass function k::new(); this.g = new(N); endfunction", "k #(byte, 3)") })
        foreach (var text in new[] { $"{type} module t; {use} o; initial begin o = new; o.g.sample(); end endmodule", $"module t; {type} {use} o; initial begin o = new; o.g.sample(); end endmodule",
                                     $"package p; {type} endpackage module t; import p::*; {use} o; initial begin o = new; o.g.sample(); end endmodule" })
        {
            var result = UhdmElaborator.Elaborate(SyntaxTree.FromText(text, "group.sv"), new ElaborationOptions { TopModule = "t" });
            AssertTrue(!result.Errors.Any() && !result.Database.ElaborationMessages.Any(), text + string.Join(' ', result.Errors.Concat(result.Database.ElaborationMessages)));
            var made = result.Database.GetFactory(UhdmObjectType.Assignment).Where(a => a.GetFieldRef("Rhs") is { Name: "new" } call && call.GetFieldList("Tf_call_args").Count == 2).ToArray();
            AssertTrue(made.Length > 0 && made.All(a => a.GetFieldRef("Rhs")!.GetFieldList("Tf_call_args")[0].Name == "this"), "the object comes first");
        }
    var stub = UhdmElaborator.Elaborate(SyntaxTree.FromText("class k; bit x; covergroup g @@(end work); c: coverpoint x { bins b = {1}; } endgroup function new(); g = new; endfunction task work(); endtask endclass module t; k o; initial begin o = new; o.g.sample(); end endmodule", "group.sv"),
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(!stub.Errors.Any() && stub.Database.ElaborationMessages.Single().Contains("VFE_COVERGROUP_NOT_COUNTED"), "an unsupported form warns and still elaborates");
});

RunTest("nested_classes_extend_by_plain_name", () =>
{
    var rt = ElabOk("""
        package p; class base; int kept; endclass
          class outer; class inner extends base; function int get(); return kept; endfunction endclass inner i; endclass endpackage
        module t; import p::*; outer o; initial begin o = new; o.i = new; end endmodule
        """, "nested.sv");
    var inner = rt.GetFactory(UhdmObjectType.ClassDefn).Single(c => c.Name == "p::outer::inner");
    AssertTrue(inner.GetFieldRef("Extends") is not null, "has its base");
});

RunTest("randsequence_names_the_production", () =>
{
    foreach (var (body, why) in new[] { ("first: again;", "production again is not defined"), ("first: { ; }; first: { ; };", "production first is defined twice") })
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; initial randsequence(first) {body} endsequence endmodule", "seq.sv"), new ElaborationOptions { TopModule = "t" });
        AssertTrue(result.Errors.Any(e => e.Contains("VFE_RANDSEQUENCE_PRODUCTION") && e.Contains(why)), why);
    }
});

RunTest("elaboration_messages_keep_array_rows", () =>
{
    var db = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; parameter logic [4:0] A[1:0][2:0] = '{'{1, 2, 3}, '{4, 5, 6}}; parameter int B[2] = '{7, 8}; $info(\"%p %p\", A, B); endmodule", "rows.sv"),
        new ElaborationOptions { TopModule = "t" }).Database;
    string message = db.ElaborationMessages.Single();
    AssertTrue(message.Contains("'{'{'h1, 'h2, 'h3}, '{'h4, 'h5, 'h6}} '{'h7, 'h8}"), message);
});

RunTest("dpi_functions_of_unused_packages_are_kept", () =>
{
    var rt = ElabOk("""
        package used_by_c; import "DPI-C" function int from_c(input int a); export "DPI-C" function to_c; function int to_c(int a); return a; endfunction endpackage
        package unused; function int plain(int a); return a; endfunction endpackage
        module t; endmodule
        """, "packages.sv");
    var names = rt.GetFactory(UhdmObjectType.Function).Select(f => f.Name).ToArray();
    AssertTrue(names.Contains("from_c") && names.Contains("to_c"), "C code sees them");
    AssertTrue(!names.Contains("plain"), "nothing sees this one");
});

RunTest("constant_conditions_and_indices_keep_their_widths", () =>
{
    static void Check(string condition, bool expected)
    {
        string text = $"module t; if ({condition}) $info(\"taken\"); else $info(\"left\"); endmodule";
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText(text, "widths.sv"), new ElaborationOptions { TopModule = "t" });
        AssertTrue(!result.Errors.Any(), string.Join(' ', result.Errors));
        string message = string.Join('|', result.Database.ElaborationMessages);
        AssertTrue(message.Contains(expected ? "taken" : "left"), $"{condition}: '{message}'");
    }
    Check("65'hffff_ffff_ffff_ffff < '0", false);
    Check("65'h1_0000_0000_0000_0000 > 65'd5", true);
    Check("4'd15 + 4'd1 == 4'd0", true);
    Check("4'd15 + 4'd1 == 0", false);
    Check("$signed(3'b100) < 0", true);
    Check("4'shF == -1", true);
    Check("(4'shF >>> 1) == -1", true);
    Check("~4'd0 == 4'd15", true);
    Check("-1 < 0", true);
    Check("$onehot0(4'sh8)", true);
    Check("$countones(4'shF) == 4", true);
    Check("4'd15 + 4'd1 inside {4'd0}", true);
});

RunTest("large_design_constants_have_values", () =>
{
    static void Check(string text, string expected)
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText(text, "designs.sv"), new ElaborationOptions { TopModule = "t" });
        AssertTrue(!result.Errors.Any(), string.Join(' ', result.Errors));
        string message = string.Join('|', result.Database.ElaborationMessages);
        AssertTrue(message.Contains(expected), $"expected '{expected}' in '{message}'");
    }
    Check("""
        package p; typedef enum logic [1:0] {A, B, C} u_t; typedef u_t [0:4] f_t; typedef f_t [0:3] o_t;
          typedef struct packed { o_t u; logic [0:3][0:4][31:0] r; logic w; } i_t;
          localparam i_t I = '{u: '{'{default: B}, '{default: C}, '{default: B}, '{A, C, C, B, C}}, r: '{default: 7}, w: 1}; endpackage
        module s #(parameter p::f_t U = '{default: p::B}); if (U == 10'b0010100110) $info("units"); endmodule
        module t; $info("%0d %0d", p::I.r[3][4], p::I.w); s #(.U(p::I.u[3])) u(); endmodule
        """, "units");
    Check("""
        package p; typedef struct packed {int a; logic [3:0] w;} c_t; localparam c_t D = '{a: 5, w: 1}, E = '{a: 9, w: 3}; parameter c_t [3:0] all = {E, D, E, D}; endpackage
        module t import p::*; #(parameter int s = 3, localparam c_t P = all[s], localparam X = P.a); $info("%0d", X); endmodule
        """, "9");
    Check("module t; function automatic logic [7:0] f(logic x); logic [7:0] r; r = '{default: x}; return r; endfunction localparam logic [7:0] K = f(1); $info(\"%0d\", K); endmodule", "255");
    Check("package p; localparam w = 12; localparam M = w'('h0_1??); endpackage module t; import p::*; logic [11:0] a; wire h = a ==? M; $info(\"elaborated\"); endmodule", "elaborated");
    Check("package p; typedef enum int {red = 1, green = 5} c_t; endpackage module t #(parameter p::c_t c = p::green); if (c.name() == \"green\") $info(\"named\"); endmodule", "named");
    Check("""
        package p; typedef struct packed { logic [7:0] a; logic [2:0] b; } r_t; typedef r_t [3:0] a_t; endpackage
        module t; $info("%0d %0d %0d", $size(p::r_t), $size(p::a_t), $high(p::r_t)); endmodule
        """, "11 4 10");
});

RunTest("wide_logarithms_and_upward_names", () =>
{
    void Check(string source, string expected)
    {
        var message = UhdmElaborator.Elaborate(SyntaxTree.FromText(source, "names.sv"), new ElaborationOptions { TopModule = "t" }).Database.ElaborationMessages.Single();
        AssertTrue(message.Contains(expected), message);
    }
    Check("""
        `define K ({32'h1004_0000, 32'h1001_1000, 32'h0} ^ {32'h1004_FFFF, 32'h1001_1FFF, 32'h7FFF})
        module t; localparam W = $clog2((`K >> 32) & {32{1'b1}}), V = $clog2(200'h1 << 130), U = $clog2((200'h1 << 130) + 1); $info("%0d %0d %0d", W, V, U); endmodule
        """, "12 130 131");
    ElabOk("""
        package p; typedef struct packed {logic [8:0] next; logic we;} d_t; typedef struct packed {d_t [3:0] K;} in_t; endpackage
        interface bus; logic [31:0] addr; endinterface
        module kv; p::in_t hi; endmodule
        module top; kv k(); bus b[4](); endmodule
        module mon; int s; wire [8:0] w = t.d.k.hi.K[s].next;
          for (genvar i = 0; i < 4; i++) begin initial $display("%h %h", t.d.b[i].addr[7:0], w); end endmodule
        module t; top d(); mon m(); endmodule
        """, "names.sv");
});

RunTest("macro_paste_beside_white_space", () =>
{
    ElabOk("""
        `define cast(s, p) \
          s ``p``_cast_i;    \
          assign ``p``_cast_i = ``p``_i
        `define st(sig, h = hw)\
        assign ``h.``sig``_rd.a = ``sig``_error;
        module t(input logic e_i);
          typedef logic lt;
          typedef struct packed {logic a; logic b;} s_t;
          struct packed {s_t k_rd;} hwx;
          logic k_error;
          `cast(lt, e);
          `st(k, hwx)
        endmodule
        """, "paste.sv");
});

RunTest("vector_pattern_errors_name_the_reason", () =>
{
    foreach (var (pattern, why) in new[] { ("'{1, 0}", "wrong item count"), ("'{4: 1, default: 0}", "duplicate or out-of-range key"), ("'{1: 1}", "missing key") })
    {
        var errors = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; wire [3:0] w; assign w = {pattern}; endmodule", "bad.sv"), new ElaborationOptions { TopModule = "t" }).Errors;
        AssertTrue(errors.Any(e => e.Contains("VFE_PACKED_PATTERN") && e.Contains(why)), why + ": " + string.Join(' ', errors));
    }
});

RunTest("generate_constructs_drop_nothing_silently", () =>
{
    static (string Errors, string Messages) Run(string body, int limit = 262144)
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; {body} endmodule", "generate.sv"), new ElaborationOptions { TopModule = "t", MaxGenerateIterations = limit });
        return (string.Join('|', result.Errors), string.Join('|', result.Database.ElaborationMessages));
    }
    static void Chooses(string body)
    {
        var (errors, messages) = Run(body);
        AssertTrue(errors.Length == 0 && messages.Contains("right") && !messages.Contains("wrong"), $"{body}: {errors} {messages}");
    }
    static void Refuses(string body, string why, int limit = 262144)
    {
        string errors = Run(body, limit).Errors;
        AssertTrue(errors.Contains("VFE_GENERATE generate.sv:1 ") && errors.Contains(why), $"{body}: {errors}");
    }
    const string Wide = "localparam logic [99:0] W = 100'd1 << 90; localparam real R = 2.5; localparam string S = \"abc\"; localparam P = \"abc\";";
    foreach (string condition in new[] { "W", "R", "W == (100'd1 << 90)", "S[1] == \"b\"", "P[7:0] == \"c\"", "S[9] == 0" })
        Chooses($"{Wide} if ({condition}) $info(\"right\"); else $info(\"wrong\");");
    Chooses("if (1'bx) $info(\"wrong\"); else $info(\"right\");");
    foreach (var (selector, wrong, right) in new[] { ("W", "100'd0", "100'd1 << 90"), ("R", "2", "2.5"), ("S", "\"abd\"", "\"abc\""), ("2'b1x", "2'b10", "2'b1x"), ("-1", "4'hf", "32'hffffffff") })
        Chooses($"{Wide} case ({selector}) {wrong}: $info(\"wrong\"); {right}: $info(\"right\"); default: $info(\"wrong\"); endcase");
    Chooses("for (genvar i = 0; i < 6000; i++) if (i == 5999) $info(\"right\");");
    Chooses("typedef enum int {A[3000], B} e; if (B == 3000) $info(\"right\"); else $info(\"wrong\");");

    Refuses("for (genvar i = 0; i < 11; i++) wire a;", "runs more than 10 times", 10);
    AssertEq(Run("for (genvar i = 0; i < 10; i++) wire a;", 10).Errors, "");
    Refuses("for (genvar i = 0; i < 4; i = i) wire a;", "reaches i = 0 twice");
    Refuses("int n; if (n) wire a;", "condition of a generate block");
    Refuses("int n; for (genvar i = 0; i < n; i++) wire a;", "condition of a generate loop");
    Refuses("int n; for (genvar i = n; i < 4; i++) wire a;", "first value");
    Refuses("int n; for (genvar i = 0; i < 4; i = i + n) wire a;", "next value");
    Refuses("int n; case (n) 0: wire a; endcase", "aren't constants");
    AssertEq(Run("int n; for (genvar i = 0; i < 9; i++) if (n) wire a;").Errors.Split('|').Length, 1);
});

RunTest("nothing_is_ignored_silently", () =>
{
    static (string Errors, string Warnings) Run(string text)
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText(text, "silent.sv"), new ElaborationOptions { TopModule = "t" });
        return (string.Join('|', result.Errors), string.Join('|', result.Database.ElaborationMessages));
    }
    static void Refuses(string text, string why)
    {
        string errors = Run(text).Errors;
        AssertTrue(errors.Contains(why), $"{text}: {errors}");
    }

    const string Bind = "module leaf; endmodule module mon; endmodule module t; leaf a(); leaf b(); endmodule bind leaf : ";
    AssertEq(Run(Bind + "t.a, t.b mon m();").Errors, "");
    Refuses(Bind + "t.a, t.c mon m();", "VFE_BIND silent.sv:1 bind lists t.c");

    Refuses("module t; int n; always @($global_clock) n++; endmodule", "VFE_GLOBAL_CLOCK silent.sv:1");
    Refuses("module t; logic a, c; global clocking g @(posedge c); endclocking global clocking h @(negedge c); endclocking endmodule", "already has a global clocking");
    Refuses("module t; logic a, c, d; global clocking g @(posedge c); endclocking assert property (@(posedge d) $future_gclk(a)); endmodule", "a clock other than the global one");
    AssertEq(Run("module t; logic a, c; global clocking g @(posedge c); endclocking assert property (@(posedge c) $future_gclk(a)); endmodule").Errors, "");

    const string Net = "module drv(output logic [7:0] q); assign q = 1; endmodule module reader(input logic [7:0] d); endmodule " +
        "module t; function automatic logic [7:0] f(input logic [7:0] d[]); return d[0]; endfunction nettype logic [7:0] n with f; nettype logic [7:0] p; n a; ";
    AssertEq(Run(Net + "assign a = 1, a = 2; reader u(a); reader v(.d(a)); p b[2]; if (1) p c; endmodule").Errors, "");
    foreach (var (use, why) in new[] { ("drv d(a);", "driven by an instance of 'drv'"), ("drv d(.q(a));", "driven by an instance of 'drv'"), ("if (1) assign a = 1;", "driven in a generate block"),
        ("assign a[0] = 1;", "driven in part"), ("assign #1 a = 1;", "with a delay"), ("n b[2];", "array of nets 'b'"), ("if (1) n b;", "net in a generate block") })
        Refuses(Net + use + " endmodule", why);
    Refuses("package q; function automatic logic f(input logic d[]); return d[0]; endfunction nettype logic n with f; endpackage module t(output q::n o); endmodule", "port 'o'");

    string warnings = Run("module c(input a, output b); assign b = a; specify (a => b) = 3; (a => b) = 4; $setup(a, posedge b, 1); $hold(posedge b, a, 1); endspecify endmodule " +
        "module t; wire a, b, d; c x(a, b); c y(a, d); initial begin $sdf_annotate(\"a\"); $sdf_annotate(\"b\"); end endmodule").Warnings;
    AssertEq(warnings.Split("VFE_IGNORED").Length - 1, 3);
});

RunTest("constants_wider_than_65536_bits", () =>
{
    var result = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; localparam logic [79999:0] W = {2{40000'd3}}; if (W[40001:39998] == 4'b1100) $info(\"right\"); endmodule", "wide.sv"),
        new ElaborationOptions { TopModule = "t" });
    AssertTrue(string.Join('|', result.Database.ElaborationMessages).Contains("right"), string.Join('|', result.Errors));
});

RunTest("unknown_digits_reach_every_constant", () =>
{
    static (string Errors, string Said) Run(string text)
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText(text, "digits.sv"), new ElaborationOptions { TopModule = "t" });
        return (string.Join('|', result.Errors), string.Join('|', result.Database.ElaborationMessages));
    }
    void Holds(string declarations, string name, string digits)
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; {declarations} endmodule", "digits.sv"), new ElaborationOptions { TopModule = "t" }).ToResult();
        AssertTrue(result.TryGetValue(out var graph, out var error), $"{declarations}: {error?.Message}");
        string value = graph!.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == name).GetFieldString("VpiValue")!;
        if (!digits.AsSpan().ContainsAny('x', 'z') && !value.StartsWith("BIN:"))
            value = "BIN:" + Convert.ToString(value.StartsWith("HEX:") ? Convert.ToInt64(value[4..], 16) : long.Parse(value[4..]), 2).PadLeft(digits.Length, '0');
        AssertEq(value, "BIN:" + digits, declarations);
    }

    const string Rows = "localparam logic [1:0][7:0] T = {8'h1?, 8'hx5}; ";
    Holds(Rows + "localparam logic [7:0] A = T[1];", "A", "0001zzzz");
    Holds(Rows + "localparam logic [7:0] A = T[0];", "A", "xxxx0101");
    Holds(Rows + "localparam logic [7:0] A = {T[1][5:2], T[0][3:0]};", "A", "01zz0101");
    Holds(Rows + "localparam logic [7:0] A = 1 > 2 ? T[0] : T[1];", "A", "0001zzzz");
    Holds("typedef struct packed {logic [3:0] a; logic [3:0] b;} s; localparam s S = '{b: 4'b1?, a: 4'bx0}; localparam logic [3:0] A = S.a;", "A", "xxx0");
    Holds("function automatic logic [7:0] f(input logic [3:0] x); return {x, 4'h3}; endfunction localparam logic [7:0] A = f(4'b1??0);", "A", "1zz00011");
    Holds("localparam bit [3:0] A = 4'b1?x1;", "A", "1001");

    Holds("typedef enum logic [7:0] {L = 8'h1?, M = 8'h20} e; localparam e A = L;", "A", "0001zzzz");

    static string Ordinary(string text)
    {
        var result = Run(text);
        AssertEq(result.Errors, "", text);
        return result.Said;
    }
    // Operators follow the rules of 11.4 for X and Z.
    void Is(string value, string digits) => Holds($"localparam logic [3:0] A = {value};", "A", digits);
    Is("8'h1? + 8'h1", "xxxx");
    Is("3'b1x1 < 5", "000x");
    Is("4'b1xz0 & 4'b0111", "0xx0");
    Is("4'b1xz0 | 4'b0110", "1110");
    Is("~4'b1xz0", "0xx1");
    Is("4'b1xz0 ^ 4'b0001", "1xx1");
    Is("4'b10x0 == 4'b01x0", "0000");
    Is("4'b10x0 == 4'b10x0", "000x");
    Is("1'bx << 1", "00x0");
    Is("4'b1x0z >> 1", "01x0");
    Is("4'b1 << 1'bx", "xxxx");
    Is("1'bx ? 4'b1100 : 4'b1010", "1xx0");
    Is("1'bx && 1'b1", "000x");
    Is("5 / 4'd0", "xxxx");
    Is("-4'b000x", "xxxx");
    Is("|4'b1x00", "0001");
    Is("^4'b1x00", "000x");
    Is("5 inside {[3:4'b1xxx]}", "000x");
    // An item has the width of the whole comparison before anything is calculated (11.6.1), and its x and z match anything (11.4.6).
    Is("8'h57 inside {('x << 1'bz)}", "0001");
    Is("(8'h57 >>> 1'h1) inside {('x << 32'sbz)}", "0001");
    Is("32'h7fff ==? (16'h8000 - 1'sbz)", "0001");
    Is("9'h100 ==? (8'hff + 8'h1)", "0001");
    Is("(8'hff + 8'h1) inside {9'b1_0000_000x}", "0001");
    Is("8'h00 ==? (8'hff + 8'h1)", "0001");
    Is("9'h000 ==? (8'hff + 8'h1)", "0000");
    Holds("localparam logic [8:0] S [2] = '{9'h100, 9'h001}; localparam logic [1:0] A = {(8'hff + 8'h1) inside {S}, (8'h0f + 8'h1) inside {S}};", "A", "10");
    const string Loop = "function automatic logic [3:0] f(input logic [3:0] x); f = 0; for (int i = 0; i < 4; i++) begin if (x[i]) f[i] = 1; else f[i] = x[i] ^ 1'b1; end endfunction ";
    Holds(Loop + "localparam logic [3:0] A = f(4'b10xz);", "A", "11xx");
    Holds("localparam logic [3:0] B = 4'b1010; localparam A = B[1'bx];", "A", "x");
    Holds("localparam logic [3:0] B = 4'b1010; localparam A = B[5:2];", "A", "xx10");
    Holds("localparam logic [3:0] S [2] = '{4'b0001, 4'b1100}; localparam logic [1:0] A = {4'b1x00 inside {S}, 4'b0001 inside {S}};", "A", "x1");
    // A function's variables start as X, or as 0 if their type has no X.
    Holds("function automatic logic [3:0] f(input int n); for (int i = 0; i < n; i++) f[i] = 1; endfunction localparam logic [3:0] A = f(2);", "A", "xx11");
    Holds("function automatic integer f(input int n); integer k; k++; return k; endfunction localparam logic [3:0] A = f(0);", "A", "xxxx");
    Holds("function automatic int f(input int n); int k; k += n; return k; endfunction localparam logic [3:0] A = f(5);", "A", "0101");
    Holds("function automatic logic [3:0] f(input int n); logic [3:0] m [2]; m[0][1] = 0; return m[n]; endfunction localparam logic [3:0] A = f(0);", "A", "xx0x");
    Holds("typedef struct packed {logic [1:0] a; bit [1:0] b;} s; function automatic logic [5:0] f(input int n); s v; v.a[0] = 1; return {v.b, v}; endfunction " +
        "localparam logic [5:0] A = f(0);", "A", "00x1xx");
    Holds("function automatic logic [3:0] f(input int n); f[0] = 1; for (int i = 1; i < 4; i++) f[i] = ~f[i-1]; endfunction localparam logic [3:0] A = f(0);", "A", "0101");
    Holds("localparam A = 1'b0 ? {3'b0, 4'b1x01}[5:1] : '1;", "A", "11111");
    // An index of more than 64 bits stays outside: this one isn't -1.
    Holds("function automatic bit [3:0] g(input bit signed [65:0] i); g = 4'b1111; g[i +: 3] = 0; endfunction localparam bit [3:0] A = g(66'h0ffffffffffffffff);", "A", "1111");

    // A result without X or Z is an ordinary constant.
    AssertTrue(Ordinary("module t; localparam int A = 4'b1x01; localparam B = 4'b1x0z === 4'b1x0z; localparam int C = $countones(4'b1x1z); logic [A:0] v; " +
        "$info(\"%0d %0d %0d %0d\", A, B, C, $bits(v)); endmodule").Contains("9 1 2 10"));
    string chosen = Ordinary("module t; if (3'b1x1 > 2) $info(\"yes\"); else $info(\"no\"); case (2'b1x) 2'b10: $info(\"known\"); 2'b1x: $info(\"same\"); endcase endmodule");
    AssertTrue(chosen.Contains("no") && chosen.Contains("same") && !chosen.Contains("yes") && !chosen.Contains("known"), chosen);
    Holds("c #(1'bx << 1) u(); endmodule module c; parameter logic [3:0] P = 0;", "P", "00x0");
    AssertTrue(Run("module c; parameter logic [7:0] P = 0; endmodule module t; c u(); defparam u.P = 8'h1?; endmodule").Errors.Contains("cannot evaluate the value given to P"));

    const string Kinds = "function automatic int f(input logic [7:0] x); casez (x) 8'b1???_????: return 1; 8'b0x??_????: return 9; 8'h0?: return 2; default: return 3; endcase endfunction " +
        "function automatic int g(input logic [7:0] x); if (x ==? 8'h?a) return 4; case (x) inside 8'h2?: return 5; [8'h50:8'h52]: return 6; default: return 7; endcase endfunction ";
    AssertTrue(Run("module t; " + Kinds + "$info(\"%0d %0d %0d %0d %0d %0d %0d\", f(8'h80), f(8'h07), f(8'h45), g(8'h3a), g(8'h21), g(8'h51), g(8'h60)); endmodule").Said.Contains("1 2 3 4 5 6 7"));
});

RunTest("default_operation_fills_every_element", () =>
{
    // Alone, {a, b} would read as the two elements a and b.
    static (long Kind, int Items) Value(string value)
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; logic [3:0] a, b; logic [7:0] w[2]; always_comb w = '{{default: {value}}}; endmodule", "fill.sv"),
            new ElaborationOptions { TopModule = "t" }).ToResult();
        AssertTrue(result.TryGetValue(out var graph, out var error), $"{value}: {error?.Message}");
        var right = graph!.GetFactory(UhdmObjectType.Assignment).Single().GetFieldRef("Rhs")!;
        return right.ObjectType == UhdmObjectType.Operation ? (right.GetFieldInt("VpiOpType"), right.GetFieldList("Operands").Count) : (0, 0);
    }
    foreach (var value in new[] { "{a, b}", "{2{a}}", "a + 4'd1", "(a ? b : a)", "8'(a)", "~a" })
        AssertEq(Value(value), ((long)UhdmVpi.VpiAssignmentPatternOp, 2), value);
    AssertEq(Value("a"), (0L, 0), "a name");
});

RunTest("forced_patterns_have_the_shape_of_their_target", () =>
{
    // Each item has the width of its field or element.
    static string Widths(string target, string value)
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText("typedef struct packed {logic [3:0] a; logic [26:0] b; logic [15:0] c;} s; " +
            $"module m; s r; logic [3:0][7:0] p; endmodule module t; s r; logic [3:0][7:0] p; m u(); initial force {target} = {value}; endmodule", "forced.sv"),
            new ElaborationOptions { TopModule = "t" }).ToResult();
        AssertTrue(result.TryGetValue(out var graph, out var error), $"{target} {value}: {error?.Message}");
        return string.Join(",", graph!.GetFactory(UhdmObjectType.Force).Single().GetFieldRef("Rhs")!.GetFieldList("Operands").Select(o => o.GetFieldInt("VpiSize")));
    }
    foreach (var (target, value, widths) in new[] { ("r", "'{a: '0, b: 27'h5, c: '1}", "4,27,16"), ("u.r", "'{4'd1, 5'd2, 3'd3}", "4,27,16"), ("$root.t.u.r", "'{default: '1}", "4,27,16"),
        ("p", "'{3: 8'h12, default: '1}", "8,8,8,8"), ("u.p", "'{1, 2, 3, 4}", "8,8,8,8") })
        AssertEq(Widths(target, value), widths, $"{target} {value}: {Widths(target, value)}");
});

RunTest("concatenation_of_one_signed_value_is_kept", () =>
{
    // {a} is unsigned, so a can't stand in for it.
    static bool Kept(string declaration, string value)
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; {declaration}; initial y = {{{value}}}; endmodule", "one.sv"),
            new ElaborationOptions { TopModule = "t" }).ToResult();
        AssertTrue(result.TryGetValue(out var graph, out var error), $"{value}: {error?.Message}");
        var right = graph!.GetFactory(UhdmObjectType.Assignment).Single().GetFieldRef("Rhs")!;
        return right.ObjectType == UhdmObjectType.Operation && right.GetFieldInt("VpiOpType") == UhdmVpi.VpiConcatOp;
    }
    AssertTrue(Kept("logic signed [7:0] a; logic [15:0] y", "a"), "a signed variable");
    AssertTrue(Kept("int a; longint y", "a"), "an int");
    AssertTrue(Kept("typedef logic signed [7:0] s_t; s_t a; logic [15:0] y", "a"), "a signed type");
    AssertTrue(!Kept("logic [7:0] a; logic [15:0] y", "a"), "an unsigned variable");
});

RunTest("bits_of_a_local_variable_in_a_constant_function", () =>
{
    var result = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; function automatic int f(input logic [6:0] a); logic [92:0] w; byte b[3]; w = 1; " +
        "return $bits(w) * 10000 + $bits(a + 9'd1) * 100 + $bits({w, a}) + $bits(b); endfunction localparam int P = f(3); endmodule", "bits.sv"),
        new ElaborationOptions { TopModule = "t" }).ToResult();
    AssertTrue(result.TryGetValue(out var graph, out var error), $"{error?.Message}");
    AssertEq(graph!.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "P").GetFieldString("VpiValue").Split(':')[1], "931024", "P");
});

RunTest("directives_and_macros_keep_their_text", () =>
{
    foreach (var text in new[]
    {
        "`define A 1\nmodule t; string s = `\"x `A y`\"; endmodule\n",
        "`define A 1\nmodule t; int x = `A\n`default_nettype none\n; endmodule\n",
        "`define A 1\n  // note\n  `A /* kept */ `A\n",
        "`define B(x) x+x\n`define A 1\nmodule t; int x = `B(`A) + `B(`B( `A )) ; endmodule\n",
        "`define T 1ns\n`timescale `T / `T\nmodule t; endmodule\n",
    })
        AssertEq(SyntaxTree.FromText(text, "kept.sv").ToSourceString(), text, text);
});

RunTest("automatic_array_in_a_static_block", () =>
{
    static bool Accepted(string text) => UhdmElaborator.Elaborate(SyntaxTree.FromText(text, "auto.sv"), new ElaborationOptions { TopModule = "t" }).Ok;
    const string Make = "module t; typedef int row_t[4]; function automatic row_t make(int k); row_t r; r[k] = 1; return r; endfunction ";
    AssertTrue(Accepted(Make + "initial begin automatic row_t r = make(1); $display(r[1]); end endmodule"), "a block");
    AssertTrue(Accepted(Make + "function int f(); automatic row_t r = make(1); return r[1]; endfunction initial $display(f()); endmodule"), "a function");
});

RunTest("a_clock_belongs_to_the_whole_sequence", () =>
{
    static UhdmDatabase Graph(string property)
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t(input logic clk, clk2, a, b); sequence s; @(posedge clk) a ##1 b; endsequence " +
            "property p; @(posedge clk) a |-> b; endproperty sequence c(ck); @(posedge ck) a; endsequence " +
            $"assert property ({property}); endmodule", "clock.sv"), new ElaborationOptions { TopModule = "t" }).ToResult();
        AssertTrue(result.TryGetValue(out var graph, out var error), $"{property}: {error?.Message}");
        return graph!;
    }
    static string Clock(UhdmNode? control) => control?.GetFieldRef("VpiCondition")?.GetFieldList("Operands")[0].Name ?? "none";
    static int Clocked(UhdmNode? node) => node is null ? 0 : (node.ObjectType == UhdmObjectType.ClockedProperty ? 1 + Clocked(node.GetFieldRef("VpiPropertyExpr")) : 0) +
        (node.ObjectType == UhdmObjectType.Operation ? node.GetFieldList("Operands").Sum(Clocked) : 0);
    // The property's own clock, and how many clocks are left inside of it.
    foreach (var (property, clock, inside) in new[]
    {
        ("@(posedge clk) s", "clk", 0), ("@(posedge clk) a ##1 b", "clk", 0), ("s |-> a", "clk", 0), ("s |-> s", "clk", 0), ("c(clk) ##1 b", "clk", 0),
        ("@(posedge clk2) s", "clk2", 1), ("@(posedge clk2) p", "clk2", 1), ("s |=> @(posedge clk2) b", "clk", 1),
    })
    {
        var spec = Graph(property).GetFactory(UhdmObjectType.AssertStmt).Single().GetFieldRef("VpiProperty")!;
        AssertEq(Clock(spec.GetFieldRef("VpiClockingEvent")), clock, property);
        AssertEq(Clocked(spec.GetFieldRef("VpiPropertyExpr")), inside, property);
    }
    // One clock for the whole of s, not only for a.
    var body = Graph("s").GetFactory(UhdmObjectType.SequenceDecl).First(d => d.Name == "s").GetFieldRef("Sequence_expr_multiclock_group")!;
    AssertEq(body.ObjectType, UhdmObjectType.ClockedProperty, "the body of s");
    AssertEq(body.GetFieldRef("VpiPropertyExpr")!.GetFieldInt("VpiOpType"), UhdmVpi.VpiCycleDelayOp, "the clocked part of s");
});

RunTest("procedural_code_waits_for_sequences", () =>
{
    static ElaborationResult Elaborate(string text) => UhdmElaborator.Elaborate(SyntaxTree.FromText("module t(input logic clk, a, b); int n; " +
        "sequence s(x); @(posedge clk) a ##1 x; endsequence " + text + " endmodule", "wait.sv"), new ElaborationOptions { TopModule = "t" });
    var result = Elaborate("always @(s(b)) n++; initial begin wait (s(b).triggered); @(s(a) or negedge clk); end assert property (s(b) |-> a);").ToResult();
    AssertTrue(result.TryGetValue(out var graph, out var error), $"{error?.Message}");
    // One event for each sequence with its arguments, however often it is used.
    AssertEq(graph!.GetFactory(UhdmObjectType.Cover).Count(), 2, "sequences that are waited for");
    AssertTrue(graph.GetFactory(UhdmObjectType.Cover).All(c => c.GetFieldBool("VpiIsCoverSequence")), "every match counts");
    AssertTrue(!Elaborate("task automatic f; bit k; @(s(k)); endtask").Ok, "an automatic variable can't be an argument (9.4.2.4)");
});

RunTest("detached_processes_and_references", () =>
{
    static string? Refused(string formals, string body)
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; task automatic f({formals}); {body} endtask endmodule", "refs.sv"),
            new ElaborationOptions { TopModule = "t" }).ToResult();
        return result.TryGetValue(out _, out var error) ? null : error!.Message;
    }
    foreach (var end in new[] { "join_any", "join_none" })
    {
        AssertTrue(Refused("ref int a", $"fork #1 a = 1; {end}")?.Contains("VFE_DETACHED_REFERENCE") == true, $"written, {end}");
        AssertTrue(Refused("ref int a[2]", $"fork begin if (a[0] > 1) $display; end {end}")?.Contains("VFE_DETACHED_REFERENCE") == true, $"read, {end}");
        AssertEq(Refused("ref int a", $"fork automatic int b = a; #1 $display(b); {end} a = 2;"), null, $"an initializer of the fork, {end}");
        AssertEq(Refused("ref static int a", $"fork #1 a = 1; {end}"), null, $"ref static, {end}");
        AssertEq(Refused("input int a, output int c", $"fork #1 $display(a); {end}"), null, $"an input, {end}");
        AssertEq(Refused("ref int a", $"fork begin automatic int a; a = 1; end {end}"), null, $"another variable of that name, {end}");
    }
    AssertEq(Refused("ref int a", "fork #1 a = 1; #2 a = 2; join"), null, "join waits");
    // In a static task the lifetime is the fault, and it is reported once.
    var once = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; int x; initial f(x); task f(ref int a); fork a = #1 2; join_none endtask endmodule", "once.sv"),
        new ElaborationOptions { TopModule = "t" }).ToResult();
    AssertTrue(!once.TryGetValue(out _, out var fault) && fault!.Message.Contains("VFE_STATIC_REF_ARGUMENT") && !fault.Message.Contains("VFE_DETACHED_REFERENCE"), $"static task: {fault?.Message}");
    AssertEq(Refused("ref event e", "fork #1 ->e; join_none"), null, "an event is a handle");
});

RunTest("counted_events_in_assignments", () =>
{
    var result = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t(input logic clk); int a, n; initial begin a <= repeat (n) @(posedge clk) 5; a = repeat (3) @(negedge clk) 6; end endmodule", "count.sv"),
        new ElaborationOptions { TopModule = "t" }).ToResult();
    AssertTrue(result.TryGetValue(out var graph, out var error), $"{error?.Message}");
    var stores = graph!.GetFactory(UhdmObjectType.Assignment).Where(a => a.GetFieldRef("Event_control") is not null).ToList();
    AssertEq(stores.Count, 2, "timed assignments");
    foreach (var store in stores)
        AssertTrue(store.GetFieldRef("Delay_control")!.GetFieldList("Attributes").Any(a => a.Name == "vfe.repeat_event.1"), "the number of events is marked");
    AssertEq(stores[0].GetFieldRef("Delay_control")!.GetFieldRef("Delay")!.Name, "n", "the number");
});

RunTest("arrays_of_records_in_constant_functions", () =>
{
    static string Value(string body, string type = "logic [31:0]")
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; typedef struct packed { logic [7:0] a; logic [3:0] b; } r_t; typedef struct { int x; int y; } u_t; " +
            $"function automatic {type} f(int n); {body} endfunction localparam {type} P = f(3); endmodule", "records.sv"), new ElaborationOptions { TopModule = "t" }).ToResult();
        AssertTrue(result.TryGetValue(out var graph, out var error), $"{body}: {error?.Message}");
        return graph!.GetFactory(UhdmObjectType.Parameter).Single(p => p.Name == "P").GetFieldString("VpiValue").Split(':')[1];
    }
    AssertEq(Value("r_t l[4]; l[n - 1].a = 5; l[2].b = 6; return l[2];"), "56", "members");
    AssertEq(Value("r_t l[2]; l = '{'{a: 3, b: 4}, '{a: 5, b: 6}}; l[0] = l[1]; return l[0];"), "56", "a pattern and a whole element");
    AssertEq(Value("u_t l[2], m[2]; l[1].x = n; m = l; m[1].y = 2; return m[1].x * 10 + m[1].y + l[1].y;"), "20", "unpacked records and a copy");
});

RunTest("members_of_the_result_of_a_call", () =>
{
    var result = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; typedef struct packed { logic signed [7:0] a; logic [3:0] b; } r_t; function automatic r_t f(int n); f = n; endfunction " +
        "int n, x; initial begin x = f(n).a; x = f(n).b[1:0]; end endmodule", "call.sv"), new ElaborationOptions { TopModule = "t" }).ToResult();
    AssertTrue(result.TryGetValue(out var graph, out var error), $"{error?.Message}");
    var member = graph!.GetFactory(UhdmObjectType.PartSelect).First(p => p.GetFieldBool("VpiStructMember"));
    AssertEq(member.GetFieldInt("VpiSize"), 8L, "the width of a");
    AssertEq(member.GetFieldRef("Actual_group")!.ObjectType, UhdmObjectType.FuncCall, "the call itself");
});

RunTest("formats_in_messages_of_the_elaboration", () =>
{
    var result = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; localparam C = 5; localparam logic [3:0] K = 4'b1010; " +
        "$info(\"%b|%o|%h|%4d|%-4d|%0b|%x\", K, K, C, C, C, C, K); endmodule", "info.sv"), new ElaborationOptions { TopModule = "t" }).ToResult();
    AssertTrue(result.TryGetValue(out var graph, out var error), $"{error?.Message}");
    AssertTrue(graph!.ElaborationMessages.Any(m => m.Contains("1010|12|00000005|   5|5   |101|a")), string.Join(" / ", graph.ElaborationMessages));
});

RunTest("queues_inside_other_arrays", () =>
{
    foreach (var use in new[] { "x = m[k][$];", "x = m[k][$-1];", "x = a[1][$];", "x = e[$][$];", "m[k].push_back(4);", "a[1].insert(0, x);", "d[1].push_front(x);", "m[k] = '{};", "m = '{};", "a[2] = '{1, 2};",
        "e.push_back('{1, 2});", "s[$][1].a = 1;", "x = s[$][i].b;", "m[k].sort; x = m[k].size();", "foreach (m[i, j]) x += m[i][j];" })
        ElabOk("module t; typedef struct packed { logic [5:0] a; logic [4:0] b; } r_t; int m[byte][$], a[3][$], d[][$], e[$][$], x, i; r_t [3:0] s[$]; byte k = -3; initial begin " + use + " end endmodule", use);
});

RunTest("methods_of_rows_without_parentheses", () =>
{
    foreach (var array in new[] { "m[int][]", "m[int][$]", "m[3][$]", "m[$][]" })
    {
        var graph = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; int {array}, n; function automatic int f(int a); int x = m[a].size; logic y = m[a].size != 0; return x; endfunction " +
            "initial begin automatic int z = m[n].size; n = f(0); end endmodule", "rows.sv"), new ElaborationOptions { TopModule = "t" }).Database;
        AssertEq(graph.Errors.Count(), 0, array);
        var calls = graph.GetFactory(UhdmObjectType.MethodFuncCall).Where(c => c.Name == "size").ToList();
        AssertEq(calls.Count, 3, array);
        AssertTrue(calls.All(c => c.GetFieldRef("Prefix")!.ObjectType == UhdmObjectType.BitSelect), $"{array} keeps the index");
    }
});

RunTest("start_values_and_patterns_of_nested_arrays", () =>
{
    foreach (var (array, count) in new[] { ("m[3][$] = '{'{1}, '{}, '{2, 3}}", 3), ("m[$][] = '{'{7}}", 1), ("m[][$] = '{2{'{4, 5}}}", 2), ("m[1:0][$] = '{{1}, {2}}", 2) })
        foreach (var place in new[] { "int " + array + "; initial $display(\"%p\", m);", "initial begin static int " + array + "; $display(\"%p\", m); end", "initial begin int " + array + "; $display(\"%p\", m); end" })
        {
            var graph = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; {place} endmodule", "starts.sv"), new ElaborationOptions { TopModule = "t" }).Database;
            AssertEq(graph.Errors.Count(), 0, place);
            // A pattern with one item stays an array, so every value is an operation, not a number.
            var value = graph.GetFactory(UhdmObjectType.ArrayVar).Select(a => a.GetFieldRef("Expr")).FirstOrDefault(e => e != null) ??
                graph.GetFactory(UhdmObjectType.Assignment).Select(a => a.GetFieldRef("Rhs")).First(e => e != null)!;
            AssertEq(value.ObjectType, UhdmObjectType.Operation, place);
            var items = value.GetFieldList("Operands");
            AssertTrue(items[^1].ObjectType == UhdmObjectType.Operation, place + " keeps its rows");
            AssertEq((int)value.GetFieldInt("VpiOpType") == UhdmVpi.VpiMultiConcatOp ? 2 : items.Count, count, place);
        }
    ElabOk("module t; int m[2][$] = '{'{1, 2}, '{}}; initial if ($bits(m[0]) == 32) $error(\"size\"); endmodule", "sizes");
});

RunTest("keyed_patterns_for_maps_of_arrays", () =>
{
    static ElaborationResult Graph(string body) => UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; {body} endmodule", "maps.sv"), new ElaborationOptions { TopModule = "t" });
    foreach (var rest in new[] { "[2]", "[$]", "[]" })
        foreach (var body in new[] { $"int m[string]{rest} = '{{\"a\": '{{1, 2}}, \"b\": '{{3, 4}}}};", $"int m[string]{rest}; initial m = '{{\"a\": '{{1, 2}}, \"b\": '{{3, 4}}}};",
                     $"class c; int m[string]{rest} = '{{\"a\": '{{1, 2}}, \"b\": '{{3, 4}}}}; endclass c o;" })
        {
            var graph = Graph(body);
            AssertEq(graph.Errors.Count(), 0, body);
            // A key and a row in turns.
            AssertTrue(graph.Database.GetFactory(UhdmObjectType.Operation).Any(o => o.GetFieldList("Operands") is { Count: 4 } parts &&
                parts[0].ObjectType == UhdmObjectType.Constant && parts[1].ObjectType == UhdmObjectType.Operation && parts[1].GetFieldList("Operands").Count == 2), body);
        }
    AssertTrue(Graph("int m[int][2] = '{1: '{1, 2}, 1: '{3, 4}};").Errors.Any(e => e.Contains("VFE_UNSUPPORTED_MAP_PATTERN")), "a key twice");
    AssertEq(Graph("int m[int][2] = '{1: '{1, 2}, default: '{default: 7}};").Errors.Count(), 0, "a default row");
});

RunTest("formals_that_are_arrays_of_arrays", () =>
{
    static ElaborationResult Graph(string text) => UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; {text} endmodule", "formals.sv"), new ElaborationOptions { TopModule = "t" });
    foreach (var formal in new[] { "int q[$][2]", "int q[$][$]", "int q[][]", "int q[2][$]", "int q[string][2]", "int q[string][$]", "pair q[$]", "pairs q", "int q[$][2][3]" })
        foreach (var direction in new[] { "input", "output", "inout", "ref" })
        {
            var graph = Graph($"typedef int pair[2]; typedef pair pairs[$]; function automatic void f({direction} {formal}); endfunction");
            AssertEq(graph.Errors.Count(), 0, direction + " " + formal);
            var function = graph.Database.GetFactory(UhdmObjectType.Function).Single(f => f.Name == "f");
            AssertEq(function.GetFieldList("Io_decls").Count, 1, formal);
            // The type of the argument is declared beside it.
            AssertTrue(function.GetFieldList("Variables").Any(v => v.Name == "q" && v.ObjectType == UhdmObjectType.ArrayVar &&
                v.GetFieldList("Attributes").Any(a => a.Name == "vfe.nested_formal.1")), formal);
        }
    AssertEq(Graph("function automatic int f; input int q[$][2]; f = q[0][1]; endfunction").Errors.Count(), 0, "the older style");
    var calls = Graph("function automatic int f(int q[$][2] = '{'{1, 2}, '{3, 4}}); return q[1][1]; endfunction initial $display(f(), f('{'{5, 6}}));");
    AssertEq(calls.Errors.Count(), 0, "defaults");
    AssertTrue(calls.Database.GetFactory(UhdmObjectType.FuncCall).Where(c => c.Name == "f").All(c =>
        c.GetFieldList("Tf_call_args") is [{ ObjectType: UhdmObjectType.Operation } rows] && rows.GetFieldList("Operands")[0].GetFieldList("Operands").Count == 2), "rows of a call");
});

RunTest("class_parameters_that_are_arrays_or_reals", () =>
{
    static ElaborationResult Graph(string text) => UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; {text} endmodule", "classes.sv"), new ElaborationOptions { TopModule = "t" });
    static int Classes(ElaborationResult graph) => graph.Database.GetFactory(UhdmObjectType.ClassDefn).Count(c => c.GetFieldList("Variables").Any(v => v.Name == "x"));
    foreach (var (parameter, first, second) in new[] {
        ("int K[2] = '{4, 5}", "'{7, 8}", "'{8, 7}"), ("string K[2] = '{\"a\", \"b\"}", "'{\"c\", \"d\"}", "'{\"c\", \"e\"}"), ("real K = 1.5", "2.5", "2.25"),
        ("bit [99:0] K = 5", "100'hf0000000000000000", "100'hf0000000000000001"), ("int K[$] = '{1, 2}", "'{3}", "'{3, 3}"), ("int K[2][2] = '{'{1, 2}, '{3, 4}}", "'{'{1, 2}, '{3, 5}}", "'{'{1, 2}, '{5, 3}}") })
    {
        var graph = Graph($"class c #({parameter}); int x; endclass c #({first}) a, b; c #({second}) d; c #({first}) e;");
        AssertEq(graph.Errors.Count(), 0, parameter);
        AssertTrue(Classes(graph) is 2 or 3, parameter + ": equal values name one class, " + Classes(graph));
    }
    AssertTrue(Graph("class c #(int K[2] = '{4, 5}); endclass c #('{1, 2, 3}) a;").Errors.Any(), "too many elements");
    AssertTrue(Graph("class c #(int K[2] = '{4, 5}); endclass int v = 1; c #('{v, 2}) a;").Errors.Any(), "a variable in the value");
});

RunTest("bare_names_of_classes_with_parameters", () =>
{
    const string source = "module t; class C #(int P = 1); static int x; static function int f(); return x + C::x; endfunction endclass typedef C D; initial begin LEFT::x = 1; $display(LEFT::f()); end endmodule";
    foreach (var (left, legal) in new[] { ("C", false), ("C#()", true), ("C#(2)", true), ("D", true) })
    {
        var graph = UhdmElaborator.Elaborate(SyntaxTree.FromText(source.Replace("LEFT", left), "names.sv"), new ElaborationOptions { TopModule = "t" });
        AssertEq(graph.Errors.Any(e => e.Contains("VFE_CLASS_TYPE names.sv:1")), !legal, left);
        if (legal) AssertEq(graph.Errors.Count(), 0, left);
    }
});

RunTest("real_constants_of_other_scopes", () =>
{
    static UhdmDatabase Graph(string text)
    {
        var graph = UhdmElaborator.Elaborate(SyntaxTree.FromText(text, "reals.sv"), new ElaborationOptions { TopModule = "t" });
        AssertEq(graph.Errors.Count(), 0, text);
        return graph.Database;
    }
    static double Value(UhdmDatabase graph, string name) => double.Parse(graph.GetFactory(UhdmObjectType.ParamAssign).First(p => p.GetFieldRef("Lhs")?.Name == name)
        .GetFieldRef("Rhs")!.GetFieldString("VpiValue").Split(':')[^1], System.Globalization.CultureInfo.InvariantCulture);
    const string package = "package p; typedef real number; localparam number A = 1.25; class c; localparam real B = 2.5; endclass endpackage localparam real U = 0.75; ";
    foreach (var (text, value) in new[] { ("localparam real C = p::A * 2;", 2.5), ("import p::*; localparam real C = A * 2;", 2.5), ("localparam real C = U + 1;", 1.75),
        ("localparam real C = p::c::B * 2;", 5.0), ("localparam p::number C = 1.5;", 1.5), ("localparam shortreal C = 0.1;", (double)0.1f) })
        AssertEq(Value(Graph(package + "module t; " + text + " endmodule"), "C"), value, text);
    AssertTrue(UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; localparam real B = missing; endmodule", "reals.sv"), new ElaborationOptions { TopModule = "t" })
        .Errors.Any(e => e.Contains("VFE_UNRESOLVED_PARAMETER")), "an unknown name isn't 0");
});

RunTest("slices_of_rows_keep_their_array", () =>
{
    var graph = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; int M[2][4]; int r[2]; int i; initial begin r = M[0][1:2]; r = M[i][i+:2]; end endmodule", "slices.sv"), new ElaborationOptions { TopModule = "t" });
    AssertEq(graph.Errors.Count(), 0, "slices");
    foreach (var kind in new[] { UhdmObjectType.PartSelect, UhdmObjectType.IndexedPartSelect })
        AssertEq(graph.Database.GetFactory(kind).Single().GetFieldRef("Actual_group")?.GetFieldString("VpiDecompile"), "vfe.subarray:1", kind.ToString());
});

RunTest("local_maps_start_as_copies", () =>
{
    foreach (var (type, rest) in new[] { ("int", "[int]"), ("string", "[int]"), ("int", "[string]"), ("logic [15:0]", "[int][]") })
        foreach (var place in new[] { $"initial begin automatic {type} u{rest} = m; end", $"function automatic void f(); {type} u{rest} = m; endfunction initial f();" })
        {
            var graph = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; {type} m{rest}; {place} endmodule", "maps.sv"), new ElaborationOptions { TopModule = "t" }).Database;
            AssertEq(graph.Errors.Count(), 0, place);
            AssertTrue(graph.GetFactory(UhdmObjectType.Assignment).Any(a => a.GetFieldRef("Lhs")?.Name == "u" && a.GetFieldRef("Rhs")?.Name == "m"), place);
        }
    foreach (var place in new[] { "int u[int] = m;", "initial begin static int u[int] = m; end" })
    {
        var graph = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; int m[int]; {place} endmodule", "maps.sv"), new ElaborationOptions { TopModule = "t" });
        AssertEq(graph.Errors.Count(), 0, place);
        AssertTrue(graph.Database.GetFactory(UhdmObjectType.ArrayVar).Any(a => a.Name == "u" && a.GetFieldRef("Expr")?.Name == "m"), place);
    }
    AssertTrue(UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; int m; int u[int] = m; endmodule", "maps.sv"), new ElaborationOptions { TopModule = "t" })
        .Errors.Any(e => e.Contains("VFE_UNSUPPORTED_MAP_PATTERN")), "a map that starts as a number");
});

RunTest("packed_dimensions_behind_a_queue_in_a_fixed_array", () =>
{
    // The first two indexes select an array element. Only the third one selects bits.
    var graph = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; int k; logic [4:0][3:0] q[0:1][$]; initial q[k][0] = q[k][1]; endmodule", "rows.sv"),
        new ElaborationOptions { TopModule = "t" }).Database;
    AssertEq(graph.Errors.Count(), 0, "errors");
    AssertTrue(graph.GetFactory(UhdmObjectType.IndexedPartSelect).Count() == 0 && graph.GetFactory(UhdmObjectType.PartSelect).Count() == 0, "no part of an element");
});

RunTest("streams_of_packed_structures_in_objects", () =>
    ElabOk("module t; typedef struct packed {logic [7:0] a, b;} s_t; class C; s_t f; endclass C c; initial begin c = new; $display(\"%h\", 16'({<<4{c.f}})); end endmodule", "stream.sv"));

RunTest("packages_imported_by_the_compilation_unit", () =>
    ElabOk("package p; typedef logic [7:0] byte_t; localparam int N = 3; endpackage import p::*; typedef byte_t [N-1:0] row_t; function automatic row_t f(byte_t b); return {N{b}}; endfunction " +
        "module t; row_t r = f(5); if ($bits(r) != 24) $error(\"size\"); endmodule", "unit.sv"));

RunTest("concatenations_as_items_of_patterns", () =>
{
    foreach (var target in new[] { "h.f", "f" })
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText("module t; class c; logic [31:0] f[3]; endclass c h; logic [31:0] f[3]; logic [15:0] a, b; " +
            $"initial {target} = '{{{{a, b}}, 5, {{2{{a}}}}}}; endmodule", "items.sv"), new ElaborationOptions { TopModule = "t" }).ToResult();
        AssertTrue(result.TryGetValue(out _, out var error), $"{target}: {error?.Message}");
    }
});

RunTest("task_defaults_share_inputs_and_keep_destinations", () =>
{
    var graph = ElabOk("""
        module t;
          int counter, dest, acc;
          task automatic update(input int x, output int y = dest, inout int z = acc,
                                input int step = x + z);
            y = step; z += x;
          endtask
          initial update(counter++);
        endmodule
        """, "task_defaults.sv");
    var args = graph.GetFactory(UhdmObjectType.TaskCall).Single(c => c.Name == "update").GetFieldList("Tf_call_args");
    AssertEq(args[1].Name, "dest", "output destination");
    AssertEq(args[2].Name, "acc", "inout destination");
    AssertEq(args[3].Name, "vfe.call_default.1", "single evaluation");
    var pairs = args[3].GetFieldList("Tf_call_args");
    AssertTrue(ReferenceEquals(pairs[1], args[0]) && ReferenceEquals(pairs[3], args[2]), "share input and inout actuals");
});

RunTest("constructor_defaults_share_one_call_input", () =>
{
    var graph = ElabOk("""
        module t;
          int calls; function automatic int g(); return calls++; endfunction
          class C; function new(int v, int n = v + 5, int sum = v + n); endfunction endclass
          C c; initial c = new(g());
        endmodule
        """, "once.sv");
    var input = graph.GetFactory(UhdmObjectType.FuncCall).Single(c => c.Name == "g");
    var markers = graph.GetFactory(UhdmObjectType.SysFuncCall).Where(c => c.Name == "vfe.constructor_default.1").ToArray();
    AssertEq(markers.Length, 2, "two defaults read v");
    foreach (var marker in markers)
        AssertTrue(ReferenceEquals(marker.GetFieldList("Tf_call_args")[1], input), "reuse the first actual");
});

RunTest("defaults_of_constructor_arguments", () =>
{
    static string? Refused(string body, string call)
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t; class b #(int N = 3); int x, y; {body} endclass class d extends b#(4); int z = 2; endclass b h; d e; int v; " +
            $"function automatic int g(); return v++; endfunction initial begin {call} e = new; end endmodule", "new.sv"), new ElaborationOptions { TopModule = "t" }).ToResult();
        return result.TryGetValue(out _, out var error) ? null : error!.Message;
    }
    const string later = "function new(int n = N * 2, m = n + 1); x = n * 100 + m; endfunction";
    foreach (var call in new[] { "h = new;", "h = new();", "h = new(1);", "h = new(.m(3));", "h = new(v > 2 ? v : 3);", "h = new((v != 0) ? {v[3:0], 2'd1} : v);" }) AssertEq(Refused(later, call), null, call);
    AssertEq(Refused(later, "h = new(g());"), null, "constructor call input");
    AssertEq(Refused(later, "h = new(v++);"), null, "constructor postincrement input");
    AssertTrue(Refused("function new(int n = y); x = n; endfunction", "h = new;")?.Contains("VFE_UNSUPPORTED_DEFAULT_ARGUMENT") == true, "a default that reads the new object");
});

RunTest("clocking_skews_with_an_edge_are_refused", () =>
{
    foreach (var skew in new[] { "output negedge a", "output posedge #1 a", "default output negedge; output a" })
        AssertTrue(!UhdmElaborator.Elaborate(SyntaxTree.FromText($"module t(input logic clk); logic a; clocking cb @(posedge clk); {skew}; endclocking initial cb.a <= 1; endmodule", "skew.sv"),
            new ElaborationOptions { TopModule = "t" }).ToResult().TryGetValue(out _, out var error) && error!.Message.Contains("VFE_UNSUPPORTED_CLOCKING_SKEW"), skew);
});

RunTest("ranges_with_a_tolerance", () =>
{
    static string Check(string a, string b) => $"module t; localparam bit A = {a}, B = {b}; if (A && !B) $error(\"in\"); endmodule";
    foreach (var (yes, no) in new[] { ("12 inside {[10 +/- 2]}", "13 inside {[10 +/- 2]}"), ("8 inside {1, [10 +/- 2]}", "7 inside {1, [10 +/- 2]}"),
        ("60 inside {[50 +%- 20]}", "61 inside {[50 +%- 20]}"), ("40 inside {[50 +%- 20]}", "39 inside {[50 +%- 20]}") })
    {
        var result = UhdmElaborator.Elaborate(SyntaxTree.FromText(Check(yes, no), "range.sv"), new ElaborationOptions { TopModule = "t" }).ToResult();
        AssertTrue(!result.TryGetValue(out _, out var error) && error!.Message.Contains("in"), $"{yes}, {no}: {error?.Message}");
        ElabOk($"module t; localparam bit A = {yes}, B = {no}; if (!A || B) $error(\"out\"); endmodule", "range.sv");
    }
});

RunTest("queue_arguments_with_packed_rows", () =>
{
    // The first index selects an element of the queue, not a bit of it.
    var db = ElabOk("""
        module t; typedef logic [1:0][2:0] q_t[$];
          function automatic int f(input q_t y); return y[0]; endfunction
          function automatic void g(input int x); string s[$] = '{$sformatf("%0d", x), "b"}; endfunction
        endmodule
        """, "queue.sv");
    var select = db.GetFactory(UhdmObjectType.BitSelect).Single(n => n.Name == "y");
    AssertTrue(select.GetFieldRef("Actual_group") is { ObjectType: UhdmObjectType.IoDecl }, "argument");
    AssertTrue(db.GetFactory(UhdmObjectType.ArrayVar).Any(n => n.Name == "s" && n.GetFieldRef("Expr") != null), "texts");
});

RunTest("ranges_that_cant_be_calculated", () =>
{
    static string Problem(string text) =>
        UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text, "range.sv")], new ElaborationOptions { TopModule = "t" }).TryGetValue(out _, out var error) ? "" : error!.Message;
    foreach (var text in new[] { "module t; logic [NOPE:0] a; endmodule", "module t; int n; logic [n:0] a; endmodule",
        "module t; int n; struct packed {logic [n:0] b;} a; endmodule", "module t; string s; logic [$bits(s)-1:0] a; endmodule" })
        AssertTrue(Problem(text).Contains("VFE_UNRESOLVED_RANGE range.sv:1"), $"{text}: {Problem(text)}");
});

RunTest("imports_of_interfaces_behind_ports", () =>
{
    const string package = "package p; localparam W = 13; typedef enum logic [1:0] {OKAY, FAIL} answer_t; endpackage\n";
    foreach (var (header, body, width) in new[] { ("", "import p::*;", 13), ("", "import p::W; import p::answer_t;", 13), ("import p::*;", "", 13), ("", "import p::*; localparam W = 5;", 5) })
    {
        var text = $$"""
            interface bus {{header}} #(parameter A = 8) (input logic clk); {{body}}
              logic [A-1:0] address; logic [W-1:0] length; logic [$bits(answer_t)-1:0] answer;
              modport source(output address, length, input answer);
            endinterface
            module user(bus.source b); assign b.length = '1; endmodule
            module t; logic clk; bus #(.A(16)) i(.clk(clk)); user u(.b(i)); endmodule
            """;
        var db = ElabOk(package + text, "imports.sv");
        foreach (var (name, bits) in new[] { ("b.address", 16), ("b.length", width), ("b.answer", 2) })
            AssertTrue(db.GetFactory(UhdmObjectType.LogicVar).Any(n => n.Name == name && n.GetFieldInt("VpiSize") == bits), $"{header}{body} {name}");
    }
});

RunTest("imports_in_generate_blocks", () =>
{
    var db = ElabOk("""
        package p; localparam W = 6; typedef enum logic [2:0] {A, B} op_t; endpackage
        module t #(parameter F = 32);
          if (F != 0) begin : m
            import p::*;
            typedef struct packed { logic [F-$bits(op_t)-1:0] rest; op_t op; } flit_t;
            logic [W-1:0] w; flit_t f;
            for (genvar i = 0; i < 2; i++) begin : c logic [W+i:0] v; end
          end
          for (genvar i = 0; i < 2; i++) begin : d import p::W; localparam X = W + i; logic [X-1:0] y; end
          if (F != 0) begin : e import p::*; localparam W = 4; logic [W-1:0] z; end
        endmodule
        """, "blocks.sv");
    long? Width(string path) => db.GetFactory(UhdmObjectType.LogicVar).Single(n => n.GetFieldString("VpiFullName")?.EndsWith(path) == true).GetFieldInt("VpiSize");
    foreach (var (path, bits) in new[] { ("t.m.w", 6), ("t.m.c[0].v", 7), ("t.m.c[1].v", 8), ("t.d[0].y", 6), ("t.d[1].y", 7), ("t.e.z", 4) })
        AssertTrue(Width(path) == bits, $"{path}: {Width(path)}");
});

RunTest("imports_in_subroutines_and_blocks", () =>
{
    var db = ElabOk("""
        package p; localparam W = 12; typedef enum logic [2:0] {A = 3, B} op_t; typedef struct packed {op_t o; logic [W-1:0] b;} s_t; endpackage
        module t #(parameter W = 5);
          typedef logic s_t;
          function automatic int f(input logic [W-1:0] x);
            logic [W-1:0] early; import p::*; logic [W-1:0] after; s_t record;
            begin : inner localparam W = 2; logic [W-1:0] own; own = '1; end
            after = '1; return after + $bits(x) + $bits(early) + $bits(s_t);
          endfunction
          task k(); import p::W; logic [W-1:0] v; v = '1; endtask
          localparam F = f(0);
          logic [F-1:0] folded;
          initial begin : b import p::*; op_t o; logic [W-1:0] w; o = B; w = '1; end
          initial begin : c logic [W-1:0] w; w = '1; end
        endmodule
        """, "bodies.sv");
    long? Width(string name, string? parent = null) => new[] { UhdmObjectType.LogicVar, UhdmObjectType.StructVar }.SelectMany(kind => db.GetFactory(kind))
        .First(n => n.Name == name && (parent == null || n.Parent?.Name == parent)).GetFieldInt("VpiSize");
    foreach (var (name, parent, bits) in new[] { ("early", null, 5), ("after", null, 12), ("record", null, 15), ("own", null, 2), ("v", "k", 12), ("w", "b", 12), ("w", "c", 5), ("folded", (string?)null, 4095 + 5 + 5 + 15) })
        AssertTrue(Width(name, parent) == bits, $"{name}: {Width(name, parent)}");
    var unknown = SyntaxTree.FromText("module t; function int f(); import nowhere::*; return 1; endfunction endmodule", "unknown.sv");
    AssertTrue(!UhdmElaborator.ElaborateResult([unknown], new ElaborationOptions { TopModule = "t" }).TryGetValue(out _, out var error) && error!.Message.Contains("VFE_PACKAGE_IMPORT"), "unknown package");
});

RunTest("constant_functions_see_their_own_scope", () =>
{
    var db = ElabOk("""
        package p; localparam W = 12; function automatic int f(int x); return W + x; endfunction endpackage
        module t #(parameter W = 5); import p::f;
          function automatic int m(int x = W); return W + x; endfunction
          localparam A = f(1); logic [A-1:0] a;
          if (1) begin : g localparam W = 8; logic [m()-1:0] b; end
          initial begin : i localparam W = 7; logic [m(1)-1:0] c; c = '1; end
        endmodule
        """, "scopes.sv");
    foreach (var (name, bits) in new[] { ("a", 13), ("b", 10), ("c", 6) })
        AssertTrue(db.GetFactory(UhdmObjectType.LogicVar).First(n => n.Name == name).GetFieldInt("VpiSize") == bits, name);
});

RunTest("imports_give_only_what_the_package_gives", () =>
{
    const string packages = """
        package c; localparam W = 3; typedef logic [6:0] t_t; endpackage
        package a; localparam W = 21; typedef logic [1:0] t_t; endpackage
        package b; import c::*; localparam N = W * 2; endpackage
        package one; import c::*; export c::W; endpackage
        package all; import c::*; export *::*; endpackage

        """;
    foreach (var (imports, own, width, type) in new[]
    {
        ("import a::*; import b::*;", "", 21, 2), ("import b::*; import a::*;", "", 21, 2), ("import one::*; import a::t_t;", "", 3, 2), ("import all::*;", "", 3, 7),
        ("import a::W; import c::*;", "", 21, 7), ("import c::*; import a::W;", "", 21, 7), ("", "localparam W = 8; import c::*;", 8, 7), ("import c::*;", "typedef logic [3:0] t_t;", 3, 4)
    })
        foreach (var text in new[] { $"module t; {imports} {own} logic [W-1:0] v; t_t w; endmodule", $"module t {imports}; {own} logic [W-1:0] v; t_t w; endmodule", $"{imports} module t; {own} logic [W-1:0] v; t_t w; endmodule",
            $"module t; initial begin {imports} {own} begin logic [W-1:0] v; t_t w; v = '1; w = '1; end end endmodule" })
        {
            var db = ElabOk(packages + text, "given.sv");
            long? Width(string name) => db.GetFactory(UhdmObjectType.LogicVar).First(n => n.Name == name).GetFieldInt("VpiSize");
            AssertTrue(Width("v") == width && Width("w") == type, $"{text}: {Width("v")} {Width("w")}");
        }
});

RunTest("local_constants_hide_outer_names", () =>
{
    var db = ElabOk("""
        module t #(parameter W = 5); enum {E = 9} e; int v; int r;
          initial begin localparam W = 2, E = 3, v = 4; r = W; r = E; r = v; end
          initial begin int W; r = W; end
          for (genvar v = 0; v < 1; v++) begin : g assign x = v; end wire [31:0] x;
        endmodule
        """, "hidden.sv");
    var values = db.GetFactory(UhdmObjectType.Assignment).Where(n => n.GetFieldRef("Lhs")?.Name == "r").Select(n => n.GetFieldRef("Rhs")!).ToArray();
    var constants = values.Take(3).Select(n => n.GetFieldString("VpiValue")?.Split(':')[^1]).ToArray();
    AssertTrue(constants is ["2", "3", "4"], string.Join(" ", constants));
    AssertTrue(values[3].GetFieldRef("Actual_group")?.ObjectType == UhdmObjectType.IntVar, "variable");
    var loop = SyntaxTree.FromText("module t; integer i; for (i = 0; i < 3; i = i + 1) begin end endmodule", "loop.sv");
    AssertTrue(!UhdmElaborator.ElaborateResult([loop], new ElaborationOptions { TopModule = "t" }).TryGetValue(out _, out var error) && error!.Message.Contains("VFE_GENERATE"), "genvar");
});

RunTest("patterns_in_parentheses", () =>
{
    // Without its type, a pattern is a plain concatenation of parts that keep their own sizes.
    const string text = """
        module t; typedef struct packed {logic [7:0] a; logic [3:0] b;} s_t; logic [15:0] v; s_t r, w = ('{a:v, b:v});
          function s_t f(s_t x); return (('{b:x.b, a:v})); endfunction
          initial begin r = PLAIN; r = GROUPED; r <= #1 GROUPED; end
        endmodule
        """;
    string plain = "'{a:v, b:v}", grouped = "( '{a:v, b:v} /* both */ )", source = text.Replace("PLAIN", plain).Replace("GROUPED", grouped);
    var tree = SyntaxTree.FromText(source, "grouped.sv");
    AssertTrue(tree.Root.ToSourceString() == source, "prints as written");
    var db = ElabOk(source, "grouped.sv");
    string Shape(UhdmNode n) => n.GetFieldList("Operands") is { Count: > 0 } parts ? $"{n.ObjectType}{n.GetFieldInt("VpiOpType")}({string.Join(",", parts.Select(Shape))})" : $"{n.ObjectType} {n.Name}";
    var values = db.GetFactory(UhdmObjectType.Assignment).Where(n => n.GetFieldRef("Lhs")?.Name == "r").Select(n => Shape(n.GetFieldRef("Rhs")!)).ToArray();
    AssertTrue(values.Length == 3 && values.Distinct().Count() == 1, string.Join(" / ", values));
});

RunTest("array_arguments_and_nested_defaults", () =>
{
    // A wrong value here is folded without a message, so the parameters check it.
    var db = ElabOk("""
        module t; typedef struct packed {logic [11:0] f0; bit [32:0] f1;} in_t; typedef struct packed {in_t f0; in_t f1; int k;} s_t; typedef logic [1:0][3:0] n_t;
          typedef struct packed {logic [7:0] a; byte b;} e_t; typedef e_t [2:0] p_t;
          function automatic int am(input int a [2][1:0]); return a[1][0] * 10 + a[0][1]; endfunction
          function automatic int ap(input n_t a [1:0], input int s); return a[1][0] * 100 + a[0][1] + s; endfunction
          function automatic s_t id(input s_t a); return a; endfunction
          localparam int M = am('{'{1, 2}, '{3, 4}}), P = ap('{'{1, 2}, '{3, 4}}, 5);
          localparam s_t D = id('{default: 1'b1}), T = '{in_t: '{default: 1}, int: 7};
          localparam p_t E [2] = '{2{'{7'sh79, 0, '0}}};
          localparam logic [15:0] X = E[1][2]; localparam logic [44:0] Y = D.f0, Z = T.f1; localparam int K = T.k;
        endmodule
        """, "arrays.sv");
    string Value(string name) => db.GetFactory(UhdmObjectType.ParamAssign).Single(a => a.GetFieldRef("Lhs")?.Name == name).GetFieldRef("Rhs")!.GetFieldString("VpiValue") ?? "";
    foreach (var (name, expected) in new[] { ("M", 41L), ("P", 208L), ("X", 0xfff9L), ("Y", (1L << 33) + 1), ("Z", (1L << 33) + 1), ("K", 7L) })
    {
        string[] parts = Value(name).Split(':');
        AssertTrue(Convert.ToInt64(parts[^1], parts[0] switch { "HEX" => 16, "BIN" => 2, _ => 10 }) == expected, $"{name} = {Value(name)}, not {expected}");
    }
});

RunTest("widths_of_later_signals_and_results", () =>
{
    var db = ElabOk("""
        package p; function automatic logic [8:0] g(int x); return x; endfunction endpackage
        module sub #(parameter int W = 5)(input logic [W-1:0] a); logic [2*W:0] inner; deep #(W+1) dd(); endmodule
        module deep #(parameter V = 3)(); logic [V-1:0][1:0] z; endmodule
        module t;
          int cyc; logic [6:0] s7[$]; logic [4:0] am[string];
          function automatic logic [5:0] f(input int x); return x; endfunction
          logic [$bits(u.a)-1:0] w12; logic [$bits(u.inner)-1:0] w25; logic [$bits(u.dd.z)-1:0] w26;
          logic [$bits(s7[cyc])-1:0] w7; logic [$bits(am["a"])-1:0] w5; logic [$bits(f(cyc))-1:0] w6; logic [$bits(p::g(cyc))-1:0] w9;
          logic [$bits($time)-1:0] w64;
          sub #(12) u(.a('0));
        endmodule
        """, "widths.sv");
    var vectors = db.GetFactory(UhdmObjectType.LogicVar).Concat(db.GetFactory(UhdmObjectType.LogicNet)).Where(n => n.Name is ['w', >= '0' and <= '9', ..]).ToArray();
    AssertTrue(vectors.Length == 8, $"{vectors.Length} vectors");
    foreach (var net in vectors)
        AssertTrue(net.GetFieldInt("VpiSize") == int.Parse(net.Name![1..]), $"{net.Name} has {net.GetFieldInt("VpiSize")} bits");
});

RunTest("deep_expansions_and_chains", () =>
{
    static string Lets(int levels) => "module t; int a; let l0(x) = x + 1; " +
        string.Concat(Enumerable.Range(1, levels).Select(i => $"let l{i}(x) = l{i - 1}(x) + 1; ")) + $"initial a = l{levels}(a); endmodule";
    ElabOk(Lets(60), "let.sv");
    var result = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(Lets(200), "let.sv")], new ElaborationOptions { TopModule = "t" });
    AssertTrue(!result.TryGetValue(out _, out var error) && error!.Message.Contains("VFE_EXPANSION_DEPTH"), $"lets: {error?.Message}");

    // The function belongs to the first net type of a chain, however long it is.
    static int Functions(int levels) => ElabOk("module t; function automatic real sum(input real d[]); return d.sum(); endfunction nettype real n0 with sum; " +
        string.Concat(Enumerable.Range(1, levels).Select(i => $"nettype n{i - 1} n{i}; ")) + $"n{levels} w; assign w = 1.0; assign w = 2.0; endmodule", "net.sv")
        .GetFactory(UhdmObjectType.FuncCall).Count();
    AssertTrue(Functions(1) > 0 && Functions(130) == Functions(1), "resolution function");
});

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed (total {passed + failed})");
return failed == 0 ? 0 : 1;


