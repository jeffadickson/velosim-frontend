using Vfe.Diagnostics;
using Vfe.Numeric;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Parsing;

public sealed class PreprocessorOptions
{
    public int MaxIncludeDepth { get; init; } = 1024;
    public List<string> Predefines { get; init; } = [];
    public List<string> Undefines { get; init; } = [];
    public LanguageVersion LanguageVersion { get; init; } = LanguageVersion.V1800_2017;
    public KeywordVersion? InitialKeywordVersion { get; init; }
    public LexerOptions LexerOptions { get; init; } = new();
    /// <summary>Receives Verilator's public comments and `systemc_* blocks. Null leaves those directives unknown.</summary>
    public VerilatorMetacomments? Metacomments { get; init; }
}

public sealed record FormalMacroArg(string Name, IReadOnlyList<Token>? DefaultTokens);

public sealed record MacroDefinition(
    string Name,
    IReadOnlyList<FormalMacroArg>? FormalArgs,
    IReadOnlyList<Token> Body,
    SourceLocation Location,
    bool IsIntrinsic = false,
    IReadOnlyList<string>? TrailingComments = null);

/// <summary>SystemVerilog preprocessor yielding lossless tokens with directive trivia.</summary>
public sealed class Preprocessor
{
    private sealed class BranchEntry(bool anyTaken, bool currentActive, bool seenElse, SourceLocation location)
    {
        public bool AnyTaken { get; set; } = anyTaken;
        public bool CurrentActive { get; set; } = currentActive;
        public bool SeenElse { get; set; } = seenElse;
        public SourceLocation Location { get; } = location;
    }

    private sealed class ExpansionFrame(string macroName, IReadOnlyList<Token> tokens, IReadOnlyList<string>? trailingComments = null)
    {
        public IReadOnlyList<string>? TrailingComments { get; } = trailingComments;
        public string MacroName { get; } = macroName;
        public IReadOnlyList<Token> Tokens { get; } = tokens;
        public int Index { get; set; }
    }

    private readonly SourceManager _sourceManager;
    private readonly DiagnosticCollection _diagnostics;
    private readonly PreprocessorOptions _options;
    private readonly Dictionary<string, MacroDefinition> _macros = [with(StringComparer.Ordinal)];
    // Macros of the command line. A `define in the source doesn't change them, as in Verilator and other simulators.
    private readonly HashSet<string> _commandLineMacros = [with(StringComparer.Ordinal)];
    private bool _readingCommandLine;
    private readonly HashSet<string> _activeMacros = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, IReadOnlyList<Token>> _macroArgs = [with(StringComparer.Ordinal)];
    private readonly VerilatorMetacomments.Scanner? _metacomments;
    private readonly Stack<Lexer> _lexerStack = [];
    private readonly Stack<ExpansionFrame> _expansionStack = [];
    private readonly Stack<BranchEntry> _branchStack = [];
    private readonly Stack<KeywordVersion> _keywordVersionStack = [];
    private readonly List<Trivia> _pendingTrivia = [];
    private readonly Stack<Token> _scratchTokens = [];
    // Expansion-stack floors of active ExpandActualArg calls: macro-call argument collection inside an
    // actual argument must never consume tokens beyond that argument's own token slice.
    private readonly List<int> _actualArgFloors = [];

    public TokenKind DefaultNetType { get; private set; } = TokenKind.WireKeyword;
    public TokenKind UnconnectedDrive { get; private set; } = TokenKind.Unknown;
    public TimeScale? DefaultTimeScale { get; private set; }
    public bool InCellDefine { get; private set; }

    public SourceManager SourceManager => _sourceManager;
    public DiagnosticCollection Diagnostics => _diagnostics;
    public PreprocessorOptions Options => _options;
    public KeywordVersion CurrentKeywordVersion =>
        _keywordVersionStack.Count > 0 ? _keywordVersionStack.Peek() : (_options.InitialKeywordVersion ?? LexerFacts.GetDefaultKeywordVersion(_options.LanguageVersion));

    public Preprocessor(SourceManager sourceManager, DiagnosticCollection diagnostics, PreprocessorOptions? options = null)
    {
        _sourceManager = sourceManager;
        _diagnostics = diagnostics;
        _options = options ?? new PreprocessorOptions();
        if (_options.Metacomments is { } sink)
            _metacomments = new VerilatorMetacomments.Scanner(sink, sourceManager);
        _keywordVersionStack.Push(_options.InitialKeywordVersion ?? LexerFacts.GetDefaultKeywordVersion(_options.LanguageVersion));

        RegisterIntrinsics();
        ApplyPredefines();
    }

    private void RegisterIntrinsics()
    {
        _macros["__FILE__"] = new MacroDefinition("__FILE__", null, [], SourceLocation.NoLocation, IsIntrinsic: true);
        _macros["__LINE__"] = new MacroDefinition("__LINE__", null, [], SourceLocation.NoLocation, IsIntrinsic: true);
    }

    private static readonly (string Name, string Value)[] s_coverageMacros =
    [
        ("SV_COV_START", "0"),      ("SV_COV_STOP", "1"),       ("SV_COV_RESET", "2"),
        ("SV_COV_CHECK", "3"),      ("SV_COV_MODULE", "10"),    ("SV_COV_HIER", "11"),
        ("SV_COV_ASSERTION", "20"), ("SV_COV_FSM_STATE", "21"), ("SV_COV_STATEMENT", "22"),
        ("SV_COV_TOGGLE", "23"),    ("SV_COV_OVERFLOW", "-2"),  ("SV_COV_ERROR", "-1"),
        ("SV_COV_NOCOV", "0"),      ("SV_COV_OK", "1"),         ("SV_COV_PARTIAL", "2"),
    ];

    private void ApplyPredefines()
    {
        void DefineOne(string name, string val)
        {
            var buf = _sourceManager.AssignTextWithName("<predefine>", $"`define {name} {val}\n");
            PushSource(buf);
            while (Next().Kind != TokenKind.EndOfFile) { }
            _pendingTrivia.Clear();
        }

        foreach (var (name, val) in s_coverageMacros)
            DefineOne(name, val);

        foreach (string def in _options.Predefines)
        {
            int eq = def.IndexOf('=');
            string name = (eq >= 0 ? def[..eq] : def).Trim();
            string val = eq >= 0 ? def[(eq + 1)..] : "1";
            if (name.Length == 0) continue;
            _readingCommandLine = true;
            DefineOne(name, val);
            _readingCommandLine = false;
        }
        foreach (string undef in _options.Undefines)
            _macros.Remove(undef.Trim());
    }

    public void PushSource(SourceBuffer buffer) =>
        _lexerStack.Push(new Lexer(buffer.Id, buffer.Data, _diagnostics, _options.LexerOptions));

    public bool IsMacroDefined(string name) => _macros.ContainsKey(name);

    public Token Next()
    {
        var tok = NextInternal();
        if (_pendingTrivia.Count > 0)
        {
            var orig = tok.TriviaList;
            var combined = new Trivia[_pendingTrivia.Count + orig.Length];
            _pendingTrivia.CopyTo(combined, 0);
            // The text of an expansion isn't printed, and neither is the white space before it. White space of the
            // source that waited for this token has to stay.
            if (_sourceManager.IsMacroLoc(tok.Location))
                for (int i = 0; i < _pendingTrivia.Count; i++)
                    if (combined[i].Kind is not (TriviaKind.Directive or TriviaKind.SkippedTokens or TriviaKind.SkippedSyntax or TriviaKind.DisabledText))
                        combined[i] = Trivia.FromText(TriviaKind.SkippedTokens, combined[i].RawText);
            Array.Copy(orig, 0, combined, _pendingTrivia.Count, orig.Length);
            _pendingTrivia.Clear();
            return tok.WithTrivia(combined);
        }
        return tok;
    }

    private Token NextInternal()
    {
        while (true)
        {
            if (_scratchTokens.Count > 0)
            {
                var scratch = _scratchTokens.Pop();
                _metacomments?.Token(scratch);
                if (scratch.Kind == TokenKind.Directive)
                {
                    HandleDirective(scratch);
                    continue;
                }
                return scratch;
            }
            if (NextFromExpansion() is Token expTok)
            {
                _metacomments?.Token(expTok);
                if (expTok.Kind == TokenKind.Directive)
                {
                    HandleDirective(expTok);
                    continue;
                }
                return expTok;
            }

            var raw = NextRawToken();
            _metacomments?.Token(raw);
            switch (raw.Kind)
            {
                case TokenKind.EndOfFile:
                    if (_lexerStack.Count > 1)
                    {
                        _lexerStack.Pop();
                        foreach (var t in raw.TriviaList)
                            _pendingTrivia.Add(t.WithLocation(raw.Location));
                        continue;
                    }
                    while (_branchStack.Count > 0)
                        _diagnostics.Add(DiagCode.MissingEndIfDirective, _branchStack.Pop().Location);
                    return raw;

                case TokenKind.Directive:
                    HandleDirective(raw);
                    break;

                case TokenKind.LineContinuation:
                    _pendingTrivia.AddRange(raw.TriviaList);
                    _pendingTrivia.Add(Trivia.FromText(TriviaKind.SkippedTokens, raw.RawText));
                    break;

                case TokenKind.MacroQuote or TokenKind.MacroTripleQuote:
                    return StringOutsideMacro(raw);

                default:
                    return raw;
            }
        }
    }

    // `"text`" outside the text of a macro is a string literal in which macros are expanded, as inside one.
    // The literal stands for the source like the expansion of a macro does, so the tree keeps what was written.
    private Token StringOutsideMacro(Token start)
    {
        List<Token> body = [];
        var written = new System.Text.StringBuilder(start.RawText);
        while (true)
        {
            bool sameLine = IsNextRawOnSameLine(allowDirectives: true);
            var tok = sameLine || start.Kind == TokenKind.MacroTripleQuote ? NextRawToken() : null;
            if (tok is null || tok.Kind == TokenKind.EndOfFile)
            {
                if (tok is not null) _scratchTokens.Push(tok);
                _diagnostics.Add(DiagCode.ExpectedClosingQuote, start.Location);
                return Literal(null);
            }
            written.Append(tok.ToFullString());
            if (tok.Kind == start.Kind) return Literal(tok);
            body.Add(tok);
        }

        Token Literal(Token? end)
        {
            var literal = Lexer.Stringify(_options.LexerOptions, start, ExpandActualArg(body), end);
            if (_sourceManager.IsMacroLoc(start.Location)) return literal;
            _pendingTrivia.AddRange(start.TriviaList);
            _pendingTrivia.Add(Trivia.FromText(TriviaKind.SkippedTokens, written.ToString()));
            var range = new SourceRange(start.Location, start.Location.Add(written.Length));
            var expansion = _sourceManager.CreateExpansionSource(start.Location, range, "", false);
            return literal.WithTrivia([]).WithLocation(new SourceLocation(expansion, 0));
        }
    }

    private Token? NextFromExpansion()
    {
        while (_expansionStack.Count > 0)
        {
            var frame = _expansionStack.Peek();
            if (frame.Index < frame.Tokens.Count)
                return frame.Tokens[frame.Index++];
            if (!string.IsNullOrEmpty(frame.MacroName))
                _activeMacros.Remove(frame.MacroName);
            _expansionStack.Pop();
            if (frame.TrailingComments is { } comments)
            {
                foreach (var c in comments) _metacomments?.Comment(c);
            }
        }
        return null;
    }

    private Token? PeekExpansionToken()
    {
        foreach (var frame in _expansionStack)
        {
            if (frame.Index < frame.Tokens.Count)
                return frame.Tokens[frame.Index];
        }
        return null;
    }

    private Token NextRawToken()
    {
        if (_scratchTokens.Count > 0) return _scratchTokens.Pop();
        if (NextFromExpansion() is Token exp) return exp;
        if (_lexerStack.Count == 0) return new Token(TokenKind.EndOfFile, "", SourceLocation.NoLocation, []);
        return _lexerStack.Peek().Lex(CurrentKeywordVersion);
    }

    private bool IsNextRawOnSameLine(bool allowDirectives = false, bool afterContinuation = false)
    {
        if (_scratchTokens.Count > 0)
        {
            var t = _scratchTokens.Peek();
            if (!afterContinuation && !t.IsOnSameLine) return false;
            if (!allowDirectives && t.Kind == TokenKind.Directive)
                return t.DirectiveKind == SyntaxKind.MacroUsage;
            return true;
        }
        if (PeekExpansionToken() is Token et)
        {
            if (!afterContinuation && !et.IsOnSameLine) return false;
            if (!allowDirectives && et.Kind == TokenKind.Directive)
                return et.DirectiveKind == SyntaxKind.MacroUsage;
            return true;
        }
        return _lexerStack.Count > 0 && _lexerStack.Peek().IsNextTokenOnSameLine(allowDirectives, afterContinuation);
    }

    private Token? NextRawOnSameLine() => IsNextRawOnSameLine() ? NextRawToken() : null;

    private bool IsNextCharOpenParen()
    {
        if (_scratchTokens.Count > 0)
        {
            var t = _scratchTokens.Peek();
            return t.Kind == TokenKind.OpenParenthesis && t.TriviaList.Length == 0;
        }
        if (PeekExpansionToken() is Token et)
        {
            return et.Kind == TokenKind.OpenParenthesis && et.TriviaList.Length == 0;
        }
        if (_lexerStack.Count == 0) return false;
        var lex = _lexerStack.Peek();
        string? src = _sourceManager[lex.BufferId];
        return src is not null && lex.Position < src.Length && src[lex.Position] == '(';
    }

    private Token NextMacroDefToken()
    {
        while (true)
        {
            var tok = NextRawToken();
            if (tok.Kind == TokenKind.LineContinuation) continue;
            return tok;
        }
    }

    private (string DisabledText, Token NextDirective) SkipDisabledBranch()
    {
        int nesting = 0;
        System.Text.StringBuilder? prefix = null;

        bool TryConsumeDisabledToken(Token tok, bool fromScratch, out Token matchedDirective)
        {
            if (tok.Kind == TokenKind.Directive)
            {
                var dk = tok.DirectiveKind;
                if (dk == SyntaxKind.DefineDirective)
                {
                    while (PeekExpansionToken() is Token nextEt)
                    {
                        if (!nextEt.IsOnSameLine) break;
                        _ = NextFromExpansion();
                    }
                    matchedDirective = default!;
                    return false;
                }
                if (dk is SyntaxKind.IfDefDirective or SyntaxKind.IfNDefDirective)
                {
                    nesting++;
                    if (fromScratch && !_sourceManager.IsMacroLoc(tok.Location))
                        (prefix ??= new()).Append(tok.ToFullString());
                    matchedDirective = default!;
                    return false;
                }
                if (dk == SyntaxKind.EndIfDirective && nesting > 0)
                {
                    nesting--;
                    if (fromScratch && !_sourceManager.IsMacroLoc(tok.Location))
                        (prefix ??= new()).Append(tok.ToFullString());
                    matchedDirective = default!;
                    return false;
                }
                if (nesting == 0 && dk is SyntaxKind.EndIfDirective or SyntaxKind.ElseDirective or SyntaxKind.ElsIfDirective)
                {
                    matchedDirective = tok;
                    return true;
                }
            }
            if (fromScratch && !_sourceManager.IsMacroLoc(tok.Location))
                (prefix ??= new()).Append(tok.ToFullString());
            matchedDirective = default!;
            return false;
        }

        while (_scratchTokens.Count > 0)
        {
            if (TryConsumeDisabledToken(_scratchTokens.Pop(), fromScratch: true, out var dir))
                return (prefix?.ToString() ?? "", dir);
        }
        while (NextFromExpansion() is Token exp)
        {
            if (TryConsumeDisabledToken(exp, fromScratch: false, out var dir))
                return (prefix?.ToString() ?? "", dir);
        }
        if (_lexerStack.Count > 0)
        {
            var (disabled, nextDir) = _lexerStack.Peek().LexDisabledBranch();
            if (prefix is { Length: > 0 })
            {
                prefix.Append(disabled);
                return (prefix.ToString(), nextDir);
            }
            return (disabled, nextDir);
        }
        return (prefix?.ToString() ?? "", Token.Empty);
    }

    private void PushDirectiveTrivia(SyntaxNode node, Token directive)
    {
        if (_expansionStack.Count == 0 || !_sourceManager.IsMacroLoc(directive.Location))
            _pendingTrivia.Add(Trivia.FromDirective(node));
    }

    // A directive in the text of a macro isn't in the source, and one in an argument is written with the use that has the
    // argument. The expansion stack alone doesn't tell, because a macro that was used before the directive may leave its
    // spent expansion there.
    private void PushDirectiveTrivia(SyntaxNode node)
    {
        if (_expansionStack.Count == 0 || _actualArgFloors.Count == 0 && node.FirstToken() is { } first && !_sourceManager.IsMacroLoc(first.Location))
            _pendingTrivia.Add(Trivia.FromDirective(node));
    }

    // A macro that stands for a part of another directive belongs to that part, not in front of the directive.
    private Token TakeTrivia(int start, Token part)
    {
        if (_pendingTrivia.Count == start) return part;
        Trivia[] taken = [.. _pendingTrivia.Skip(start), .. part.TriviaList];
        _pendingTrivia.RemoveRange(start, _pendingTrivia.Count - start);
        return part.WithTrivia(taken);
    }

    private void HandleDirective(Token directive)
    {
        var kind = directive.DirectiveKind;
        switch (kind)
        {
            case SyntaxKind.DefineDirective: HandleDefine(directive); break;
            case SyntaxKind.UndefDirective: HandleUndef(directive); break;
            case SyntaxKind.UndefineAllDirective:
                foreach (string k in _macros.Where(kv => !kv.Value.IsIntrinsic && !_commandLineMacros.Contains(kv.Key)).Select(static kv => kv.Key).ToList())
                    _macros.Remove(k);
                PushDirectiveTrivia(new SimpleDirectiveSyntax(SyntaxKind.UndefineAllDirective, directive));
                break;
            case SyntaxKind.IfDefDirective or SyntaxKind.IfNDefDirective:
                HandleIfDef(directive, kind);
                break;
            case SyntaxKind.ElsIfDirective: HandleElsIf(directive); break;
            case SyntaxKind.ElseDirective: HandleElse(directive); break;
            case SyntaxKind.EndIfDirective: HandleEndIf(directive); break;
            case SyntaxKind.IncludeDirective: HandleInclude(directive); break;
            case SyntaxKind.TimeScaleDirective: HandleTimeScale(directive); break;
            case SyntaxKind.DefaultNetTypeDirective: HandleDefaultNetType(directive); break;
            case SyntaxKind.UnconnectedDriveDirective: HandleUnconnectedDrive(directive); break;
            case SyntaxKind.NoUnconnectedDriveDirective:
                UnconnectedDrive = TokenKind.Unknown;
                PushDirectiveTrivia(new SimpleDirectiveSyntax(SyntaxKind.NoUnconnectedDriveDirective, directive));
                break;
            case SyntaxKind.CellDefineDirective:
                InCellDefine = true;
                PushDirectiveTrivia(new SimpleDirectiveSyntax(SyntaxKind.CellDefineDirective, directive));
                break;
            case SyntaxKind.EndCellDefineDirective:
                InCellDefine = false;
                PushDirectiveTrivia(new SimpleDirectiveSyntax(SyntaxKind.EndCellDefineDirective, directive));
                break;
            case SyntaxKind.ResetAllDirective:
                DefaultNetType = TokenKind.WireKeyword;
                UnconnectedDrive = TokenKind.Unknown;
                DefaultTimeScale = null;
                InCellDefine = false;
                PushDirectiveTrivia(new SimpleDirectiveSyntax(SyntaxKind.ResetAllDirective, directive));
                break;
            case SyntaxKind.BeginKeywordsDirective: HandleBeginKeywords(directive); break;
            case SyntaxKind.EndKeywordsDirective:
                if (_keywordVersionStack.Count > 1) _keywordVersionStack.Pop();
                else _diagnostics.Add(DiagCode.MismatchedEndKeywordsDirective, directive.Location);
                PushDirectiveTrivia(new SimpleDirectiveSyntax(SyntaxKind.EndKeywordsDirective, directive));
                break;
            case SyntaxKind.LineDirective: HandleLineDirective(directive); break;
            case SyntaxKind.PragmaDirective: HandlePragma(directive); break;
            case SyntaxKind.DefaultDecayTimeDirective:
                PushDirectiveTrivia(new DefaultDecayTimeDirectiveSyntax(directive, NextRawOnSameLine() ?? Token.Missing(TokenKind.IntegerLiteral, directive.Location)));
                break;
            case SyntaxKind.DefaultTriregStrengthDirective:
                PushDirectiveTrivia(new DefaultTriregStrengthDirectiveSyntax(directive, NextRawOnSameLine() ?? Token.Missing(TokenKind.IntegerLiteral, directive.Location)));
                break;
            case SyntaxKind.DelayModeDistributedDirective
                or SyntaxKind.DelayModePathDirective
                or SyntaxKind.DelayModeUnitDirective
                or SyntaxKind.DelayModeZeroDirective
                or SyntaxKind.ProtectDirective
                or SyntaxKind.EndProtectDirective
                or SyntaxKind.ProtectedDirective
                or SyntaxKind.EndProtectedDirective:
                PushDirectiveTrivia(new SimpleDirectiveSyntax(kind, directive));
                break;
            case SyntaxKind.MacroUsage:
                HandleMacroUsage(directive);
                break;
            default:
                _diagnostics.Add(DiagCode.UnknownDirective, directive.Location).AddArg(directive.RawText);
                _pendingTrivia.AddRange(directive.TriviaList);
                _pendingTrivia.Add(Trivia.FromText(TriviaKind.SkippedTokens, directive.RawText));
                break;
        }
    }

    private void HandleDefine(Token directive)
    {
        var nameTok = NextRawOnSameLine();
        if (nameTok is null || (nameTok.Kind != TokenKind.Identifier && !LexerFacts.IsKeyword(nameTok.Kind)))
        {
            if (nameTok is not null) _scratchTokens.Push(nameTok);
            _diagnostics.Add(DiagCode.ExpectedIdentifier, directive.Location);
            PushDirectiveTrivia(new DefineDirectiveSyntax(directive, Token.Missing(TokenKind.Identifier, directive.Location), null, TokenList.Empty));
            return;
        }

        string macroName = nameTok.ValueText;
        MacroFormalArgumentListSyntax? formalSyntax = null;
        List<FormalMacroArg>? formalDefs = null;

        if (IsNextCharOpenParen())
        {
            var openParen = NextRawToken();
            List<SyntaxElement<MacroFormalArgumentSyntax>> argElems = [];
            formalDefs = [];
            Token closeParen;

            formalLoop: while (true)
            {
                var tok = NextMacroDefToken();
                if (tok.Kind is TokenKind.CloseParenthesis or TokenKind.EndOfFile)
                {
                    closeParen = tok;
                    break formalLoop;
                }
                if (tok.Kind == TokenKind.Comma)
                {
                    argElems.Add(tok);
                    continue formalLoop;
                }

                string argName = tok.ValueText;
                MacroArgumentDefaultSyntax? defaultSyntax = null;
                List<Token>? defaultToks = null;

                var peek = NextMacroDefToken();
                Token sepTok;
                if (peek.Kind == TokenKind.Equals)
                {
                    List<Token> dtoks = [];
                    int pd = 0, bd = 0, kd = 0;
                    while (true)
                    {
                        var dt = NextMacroDefToken();
                        if (dt.Kind == TokenKind.EndOfFile) { sepTok = dt; break; }
                        if (pd == 0 && bd == 0 && kd == 0 && dt.Kind is TokenKind.Comma or TokenKind.CloseParenthesis)
                        {
                            sepTok = dt;
                            break;
                        }
                        switch (dt.Kind)
                        {
                            case TokenKind.OpenParenthesis: pd++; break;
                            case TokenKind.CloseParenthesis: pd = Math.Max(0, pd - 1); break;
                            case TokenKind.OpenBrace or TokenKind.ApostropheOpenBrace: bd++; break;
                            case TokenKind.CloseBrace: bd = Math.Max(0, bd - 1); break;
                            case TokenKind.OpenBracket: kd++; break;
                            case TokenKind.CloseBracket: kd = Math.Max(0, kd - 1); break;
                        }
                        dtoks.Add(dt);
                    }
                    defaultToks = dtoks;
                    defaultSyntax = new MacroArgumentDefaultSyntax(peek, new TokenList(dtoks));
                }
                else
                {
                    sepTok = peek;
                }

                formalDefs.Add(new FormalMacroArg(argName, defaultToks));
                argElems.Add(new MacroFormalArgumentSyntax(tok, defaultSyntax));

                if (sepTok.Kind == TokenKind.Comma)
                {
                    argElems.Add(sepTok);
                }
                else if (sepTok.Kind == TokenKind.CloseParenthesis)
                {
                    closeParen = sepTok;
                    break formalLoop;
                }
                else
                {
                    closeParen = Token.Missing(TokenKind.CloseParenthesis, sepTok.Location);
                    _scratchTokens.Push(sepTok);
                    break formalLoop;
                }
            }

            formalSyntax = new MacroFormalArgumentListSyntax(openParen, new SeparatedSyntaxList<MacroFormalArgumentSyntax>(argElems), closeParen);
        }

        List<Token> body = [];
        List<Token> bodyForDef = [];
        bool cont = false;
        List<Trivia> spaceBefore = [];
        while (true)
        {
            if (!IsNextRawOnSameLine(allowDirectives: true, afterContinuation: cont)) break;
            var tok = NextRawToken();
            if (tok.Kind == TokenKind.EndOfFile) { _scratchTokens.Push(tok); break; }
            if (tok.Kind == TokenKind.LineContinuation)
            {
                body.Add(tok);
                cont = true;
                spaceBefore.AddRange(tok.TriviaList);
                continue;
            }
            var defTok = tok;
            if (cont)
            {
                // The space before the backslash is part of the text that `" keeps.
                if (defTok.IsOnSameLine) spaceBefore.Add(Trivia.FromNewline(isCr: false, hasLf: true));
                if (spaceBefore.Count > 0) defTok = defTok.WithTrivia([.. spaceBefore, .. defTok.TriviaList]);
                spaceBefore.Clear();
                cont = false;
            }
            bodyForDef.Add(defTok);
            body.Add(tok);
        }

        // The comments after a body's last token are lexed as trivia of whatever follows the definition.
        IReadOnlyList<string>? trailing = null;
        if (_metacomments is not null && _scratchTokens.Count == 0 && PeekExpansionToken() is null
            && _lexerStack.TryPeek(out var lexer))
        {
            trailing = lexer.PeekCommentsOnLine();
            _metacomments.SkipComments(trailing.Count);
        }
        if (_readingCommandLine) _commandLineMacros.Add(macroName);
        if (_readingCommandLine || !_commandLineMacros.Contains(macroName))
            _macros[macroName] = new MacroDefinition(macroName, formalDefs, bodyForDef, nameTok.Location,
                TrailingComments: trailing is { Count: > 0 } ? trailing : null);
        else if (!SameText(_macros[macroName].Body, bodyForDef))
            _diagnostics.Add(DiagCode.OverriddenMacro, nameTok.Location).AddArg(macroName);
        PushDirectiveTrivia(new DefineDirectiveSyntax(directive, nameTok, formalSyntax, new TokenList(body)));
    }

    private static bool SameText(IReadOnlyList<Token> a, IReadOnlyList<Token> b) =>
        a.Select(static t => t.RawText).SequenceEqual(b.Select(static t => t.RawText));

    private void HandleUndef(Token directive)
    {
        var name = NextRawOnSameLine();
        if (name is null)
        {
            _diagnostics.Add(DiagCode.ExpectedIdentifier, directive.Location);
            name = Token.Missing(TokenKind.Identifier, directive.Location);
        }
        else
        {
            _macros.Remove(name.ValueText);
            _commandLineMacros.Remove(name.ValueText);
        }
        PushDirectiveTrivia(new UndefDirectiveSyntax(directive, name));
    }

    // --- Conditional directives ---

    private const int MaxConditionalSize = 8192;
    private int _conditionalSize;

    private (ConditionalDirectiveExpressionSyntax Expr, bool Value) ParseConditionalExpr()
    {
        _conditionalSize = 0;
        return ParseCondOr();
    }

    private (ConditionalDirectiveExpressionSyntax Expr, bool Value) ParseCondOr()
    {
        var (left, val) = ParseCondAnd();
        while (IsNextRawOnSameLine())
        {
            var tok = NextRawToken();
            if (tok.Kind is TokenKind.DoubleOr or TokenKind.MinusArrow or TokenKind.LessThanMinusArrow)
            {
                var (right, rval) = ParseCondAnd();
                val = tok.Kind switch
                {
                    TokenKind.DoubleOr => val || rval,
                    TokenKind.MinusArrow => !val || rval,
                    TokenKind.LessThanMinusArrow => val == rval,
                    _ => val,
                };
                left = new BinaryConditionalDirectiveExpressionSyntax(left, tok, right);
            }
            else
            {
                _scratchTokens.Push(tok);
                break;
            }
        }
        return (left, val);
    }

    private (ConditionalDirectiveExpressionSyntax Expr, bool Value) ParseCondAnd()
    {
        var (left, val) = ParseCondPrimary();
        while (IsNextRawOnSameLine())
        {
            var tok = NextRawToken();
            if (tok.Kind == TokenKind.DoubleAnd)
            {
                var (right, rval) = ParseCondPrimary();
                val = val && rval;
                left = new BinaryConditionalDirectiveExpressionSyntax(left, tok, right);
            }
            else
            {
                _scratchTokens.Push(tok);
                break;
            }
        }
        return (left, val);
    }

    private (ConditionalDirectiveExpressionSyntax Expr, bool Value) ParseCondPrimary()
    {
        var tok = NextRawOnSameLine();
        // Every operand and operator passes through here, so this bounds the tree's height.
        if (tok is not null && ++_conditionalSize > MaxConditionalSize)
        {
            _diagnostics.Add(DiagCode.ParseTreeTooDeep, tok.Location);
            while (NextRawOnSameLine() is not null) { }
            tok = null;
        }
        if (tok is null)
            return (new NamedConditionalDirectiveExpressionSyntax(Token.Missing(TokenKind.Identifier, SourceLocation.NoLocation)), false);

        if (tok.Kind == TokenKind.Exclamation)
        {
            var (op, v) = ParseCondPrimary();
            return (new UnaryConditionalDirectiveExpressionSyntax(tok, op), !v);
        }
        if (tok.Kind == TokenKind.OpenParenthesis)
        {
            var (op, v) = ParseCondOr();
            var close = NextRawOnSameLine();
            if (close is null || close.Kind != TokenKind.CloseParenthesis)
            {
                if (close is not null) _scratchTokens.Push(close);
                close = Token.Missing(TokenKind.CloseParenthesis, tok.Location);
            }
            return (new ParenthesizedConditionalDirectiveExpressionSyntax(tok, op, close), v);
        }
        bool defined = _macros.ContainsKey(tok.ValueText);
        return (new NamedConditionalDirectiveExpressionSyntax(tok), defined);
    }

    private void HandleIfDef(Token directive, SyntaxKind kind)
    {
        var (expr, condVal) = ParseConditionalExpr();
        bool take = kind == SyntaxKind.IfNDefDirective ? !condVal : condVal;
        _branchStack.Push(new BranchEntry(take, take, seenElse: false, directive.Location));

        if (!take)
        {
            var (disabled, nextDir) = SkipDisabledBranch();
            List<Token> disabledToks = disabled.Length > 0
                ? [new Token(TokenKind.Unknown, "", SourceLocation.NoLocation, [Trivia.FromText(TriviaKind.DisabledText, disabled)])]
                : [];
            var dirNode = new ConditionalBranchDirectiveSyntax(kind, directive, expr, new TokenList(disabledToks));
            if (_expansionStack.Count > 0 && _sourceManager.IsMacroLoc(directive.Location))
            {
                if (disabled.Length > 0)
                    _pendingTrivia.Add(Trivia.FromText(TriviaKind.DisabledText, disabled));
            }
            else
            {
                PushDirectiveTrivia(dirNode, directive);
            }
            if (nextDir.Kind == TokenKind.Directive) HandleDirective(nextDir);
            else if (!nextDir.IsEmpty) _scratchTokens.Push(nextDir);
        }
        else
        {
            PushDirectiveTrivia(new ConditionalBranchDirectiveSyntax(kind, directive, expr, TokenList.Empty), directive);
        }
    }

    private void HandleElsIf(Token directive)
    {
        var (expr, condVal) = ParseConditionalExpr();
        bool take = false;
        if (_branchStack.Count > 0)
        {
            var top = _branchStack.Peek();
            if (top.SeenElse)
                _diagnostics.Add(DiagCode.UnexpectedConditionalDirective, directive.Location);
            else if (top.AnyTaken)
                top.CurrentActive = false;
            else if (condVal)
            {
                top.AnyTaken = true;
                top.CurrentActive = true;
                take = true;
            }
            else
                top.CurrentActive = false;
        }
        else
        {
            _diagnostics.Add(DiagCode.UnexpectedConditionalDirective, directive.Location);
        }

        if (!take)
        {
            var (disabled, nextDir) = SkipDisabledBranch();
            List<Token> disabledToks = disabled.Length > 0
                ? [new Token(TokenKind.Unknown, "", SourceLocation.NoLocation, [Trivia.FromText(TriviaKind.DisabledText, disabled)])]
                : [];
            var dirNode = new ConditionalBranchDirectiveSyntax(SyntaxKind.ElsIfDirective, directive, expr, new TokenList(disabledToks));
            if (_expansionStack.Count > 0 && _sourceManager.IsMacroLoc(directive.Location))
            {
                if (disabled.Length > 0)
                    _pendingTrivia.Add(Trivia.FromText(TriviaKind.DisabledText, disabled));
            }
            else
            {
                PushDirectiveTrivia(dirNode, directive);
            }
            if (nextDir.Kind == TokenKind.Directive) HandleDirective(nextDir);
            else if (!nextDir.IsEmpty) _scratchTokens.Push(nextDir);
        }
        else
        {
            PushDirectiveTrivia(new ConditionalBranchDirectiveSyntax(SyntaxKind.ElsIfDirective, directive, expr, TokenList.Empty), directive);
        }
    }

    private void HandleElse(Token directive)
    {
        bool take = false;
        if (_branchStack.Count > 0)
        {
            var top = _branchStack.Peek();
            if (top.SeenElse)
                _diagnostics.Add(DiagCode.UnexpectedConditionalDirective, directive.Location);
            else
            {
                top.SeenElse = true;
                take = !top.AnyTaken;
                top.AnyTaken = true;
                top.CurrentActive = take;
            }
        }
        else
        {
            _diagnostics.Add(DiagCode.UnexpectedConditionalDirective, directive.Location);
        }

        if (!take)
        {
            var (disabled, nextDir) = SkipDisabledBranch();
            List<Token> disabledToks = disabled.Length > 0
                ? [new Token(TokenKind.Unknown, "", SourceLocation.NoLocation, [Trivia.FromText(TriviaKind.DisabledText, disabled)])]
                : [];
            var dirNode = new UnconditionalBranchDirectiveSyntax(SyntaxKind.ElseDirective, directive, new TokenList(disabledToks));
            if (_expansionStack.Count > 0 && _sourceManager.IsMacroLoc(directive.Location))
            {
                if (disabled.Length > 0)
                    _pendingTrivia.Add(Trivia.FromText(TriviaKind.DisabledText, disabled));
            }
            else
            {
                PushDirectiveTrivia(dirNode, directive);
            }
            if (nextDir.Kind == TokenKind.Directive) HandleDirective(nextDir);
            else if (!nextDir.IsEmpty) _scratchTokens.Push(nextDir);
        }
        else
        {
            PushDirectiveTrivia(new UnconditionalBranchDirectiveSyntax(SyntaxKind.ElseDirective, directive, TokenList.Empty), directive);
        }
    }

    private void HandleEndIf(Token directive)
    {
        if (_branchStack.Count > 0) _branchStack.Pop();
        else _diagnostics.Add(DiagCode.UnexpectedConditionalDirective, directive.Location);
        PushDirectiveTrivia(new UnconditionalBranchDirectiveSyntax(SyntaxKind.EndIfDirective, directive, TokenList.Empty));
    }

    private void HandleInclude(Token directive)
    {
        var dirLoc = directive.Location;
        Token fileTok;
        if (NextFromExpansion() is Token exp)
        {
            fileTok = exp;
            if (fileTok.Kind == TokenKind.LessThan)
            {
                var sb = new System.Text.StringBuilder("<");
                while (NextFromExpansion() is Token t)
                {
                    sb.Append(t.RawText);
                    if (t.Kind == TokenKind.GreaterThan) break;
                }
                fileTok = new Token(TokenKind.IncludeFileName, sb.ToString(), fileTok.Location, fileTok.TriviaList);
            }
        }
        else if (_lexerStack.Count > 0)
        {
            fileTok = _lexerStack.Peek().LexIncludeFileName();
        }
        else
        {
            fileTok = Token.Missing(TokenKind.IncludeFileName, dirLoc);
        }

        if (fileTok.Kind == TokenKind.Directive && fileTok.DirectiveKind == SyntaxKind.MacroUsage)
        {
            int start = _pendingTrivia.Count;
            HandleMacroUsage(fileTok);
            fileTok = NextFromExpansion() ?? Token.Missing(TokenKind.IncludeFileName, dirLoc);
            if (fileTok.Kind == TokenKind.LessThan)
            {
                var sb = new System.Text.StringBuilder("<");
                while (NextFromExpansion() is Token t)
                {
                    sb.Append(t.RawText);
                    if (t.Kind == TokenKind.GreaterThan) break;
                }
                fileTok = new Token(TokenKind.IncludeFileName, sb.ToString(), fileTok.Location, fileTok.TriviaList);
            }
            fileTok = TakeTrivia(start, fileTok);
        }

        bool isSystem = fileTok.RawText.StartsWith('<');
        string pathStr = fileTok.Value is TextTokenValue tv
            ? tv.Text
            : fileTok.RawText.Length >= 2 && fileTok.RawText[0] is '"' or '<'
                ? fileTok.RawText[1..^1]
                : fileTok.RawText;

        PushDirectiveTrivia(new IncludeDirectiveSyntax(directive, fileTok));

        if (_lexerStack.Count >= _options.MaxIncludeDepth)
        {
            _diagnostics.Add(DiagCode.ExceededMaxIncludeDepth, dirLoc);
            return;
        }

        if (pathStr.Length > 0)
        {
            SourceLocation searchLoc = _lexerStack.Count > 0
                ? new SourceLocation(_lexerStack.Peek().BufferId, 0)
                : dirLoc;
            var headerResult = _sourceManager.TryReadHeader(pathStr, searchLoc, isSystem);
            if (headerResult.IsError && searchLoc != dirLoc)
                headerResult = _sourceManager.TryReadHeader(pathStr, dirLoc, isSystem);

            if (headerResult.TryGetValue(out SourceBuffer b))
                PushSource(b);
            else
                _diagnostics.Add(DiagCode.CouldNotOpenIncludeFile, dirLoc).AddArg(pathStr);
        }
    }

    private void HandleTimeScale(Token directive)
    {
        var loc = directive.Location;
        var unitTok = ParseTimeScaleToken(loc);
        var slash = NextRawOnSameLine();
        if (slash is null || slash.Kind != TokenKind.Slash)
        {
            if (slash is not null) _scratchTokens.Push(slash);
            slash = Token.Missing(TokenKind.Slash, loc);
        }
        var precTok = ParseTimeScaleToken(loc);

        if (ParseTsValue(unitTok) is TimeScaleValue u && ParseTsValue(precTok) is TimeScaleValue p)
            DefaultTimeScale = new TimeScale(u, p);

        // The two-argument form, because a macro used above may leave its spent expansion on the stack.
        PushDirectiveTrivia(new TimeScaleDirectiveSyntax(directive, unitTok, slash, precTok), directive);
    }

    private Token ParseTimeScaleToken(SourceLocation fallback)
    {
        int start = _pendingTrivia.Count;
        var tok = NextRawOnSameLine();
        // IEEE 1800-2023 22.5.1: a text macro may stand for any part of another directive.
        while (tok is { Kind: TokenKind.Directive, DirectiveKind: SyntaxKind.MacroUsage })
        {
            HandleMacroUsage(tok);
            tok = NextFromExpansion() ?? NextRawOnSameLine();
        }
        tok = TakeTrivia(start, tok ?? Token.Missing(TokenKind.TimeLiteral, fallback));
        if (tok.Kind == TokenKind.TimeLiteral) return tok;
        if (tok.Kind == TokenKind.IntegerLiteral && NextRawOnSameLine() is Token next)
        {
            if (TimeUnit.FromSuffix(next.RawText) is TimeUnit unit)
            {
                double val = tok.IntValue?.AsUInt64() ?? 1;
                return new Token(TokenKind.TimeLiteral, tok.RawText + next.ToFullString(), tok.Location, tok.TriviaList,
                    value: new TimeTokenValue(val, unit));
            }
            _scratchTokens.Push(next);
        }
        return tok;
    }

    private static TimeScaleValue? ParseTsValue(Token tok) =>
        tok.Value is TimeTokenValue tv ? TimeScaleValue.FromLiteral(tv.Value, tv.Unit) : null;

    private void HandleDefaultNetType(Token directive)
    {
        var netType = NextRawOnSameLine();
        if (netType is null)
        {
            _diagnostics.Add(DiagCode.ExpectedNetType, directive.Location);
            netType = Token.Missing(TokenKind.WireKeyword, directive.Location);
        }
        else if (netType.RawText == "none")
            DefaultNetType = TokenKind.Unknown;
        else if (SyntaxFacts.IsNetType(netType.Kind))
            DefaultNetType = netType.Kind;
        else
            _diagnostics.Add(DiagCode.ExpectedNetType, netType.Location);

        PushDirectiveTrivia(new DefaultNetTypeDirectiveSyntax(directive, netType));
    }

    private void HandleUnconnectedDrive(Token directive)
    {
        var strength = NextRawOnSameLine() ?? Token.Missing(TokenKind.Pull0Keyword, directive.Location);
        if (strength.Kind is TokenKind.Pull0Keyword or TokenKind.Pull1Keyword)
            UnconnectedDrive = strength.Kind;
        PushDirectiveTrivia(new UnconnectedDriveDirectiveSyntax(directive, strength));
    }

    private void HandleBeginKeywords(Token directive)
    {
        var ver = NextRawOnSameLine() ?? Token.Missing(TokenKind.StringLiteral, directive.Location);
        if (ver.Kind == TokenKind.StringLiteral)
        {
            if (LexerFacts.GetKeywordVersion(ver.ValueText) is KeywordVersion kv)
                _keywordVersionStack.Push(kv);
            else
                _diagnostics.Add(DiagCode.UnrecognizedKeywordVersion, ver.Location);
        }
        PushDirectiveTrivia(new BeginKeywordsDirectiveSyntax(directive, ver));
    }

    private void HandleLineDirective(Token directive)
    {
        var loc = directive.Location;
        var lineNum = NextRawOnSameLine() ?? Token.Missing(TokenKind.IntegerLiteral, loc);
        var fileName = NextRawOnSameLine() ?? Token.Missing(TokenKind.StringLiteral, loc);
        var level = NextRawOnSameLine() ?? Token.Missing(TokenKind.IntegerLiteral, loc);

        if (lineNum.IntValue?.AsUInt64() is ulong ln && fileName.Kind == TokenKind.StringLiteral)
        {
            byte lvl = (byte)(level.IntValue?.AsUInt64() ?? 0);
            _sourceManager.AddLineDirective(loc, (int)ln, fileName.ValueText, lvl);
        }
        PushDirectiveTrivia(new LineDirectiveSyntax(directive, lineNum, fileName, level));
    }

    private void HandlePragma(Token directive)
    {
        var loc = directive.Location;
        var name = NextRawOnSameLine() ?? Token.Missing(TokenKind.Identifier, loc);
        List<SyntaxElement<PragmaExpressionSyntax>> args = [];
        while (NextRawOnSameLine() is Token tok)
        {
            if (tok.Kind == TokenKind.Comma) args.Add(tok);
            else args.Add(ParsePragmaExpr(tok));
        }
        PushDirectiveTrivia(new PragmaDirectiveSyntax(directive, name, new SeparatedSyntaxList<PragmaExpressionSyntax>(args)));
    }

    private PragmaExpressionSyntax ParsePragmaExpr(Token first)
    {
        if (first.Kind == TokenKind.OpenParenthesis)
        {
            List<SyntaxElement<PragmaExpressionSyntax>> vals = [];
            Token close;
            while (true)
            {
                var tok = NextRawOnSameLine();
                if (tok is null) { close = Token.Missing(TokenKind.CloseParenthesis, first.Location); break; }
                if (tok.Kind == TokenKind.CloseParenthesis) { close = tok; break; }
                if (tok.Kind == TokenKind.Comma) vals.Add(tok);
                else vals.Add(ParsePragmaExpr(tok));
            }
            return new ParenPragmaExpressionSyntax(first, new SeparatedSyntaxList<PragmaExpressionSyntax>(vals), close);
        }
        if (NextRawOnSameLine() is Token next)
        {
            if (next.Kind == TokenKind.Equals)
            {
                var valTok = NextRawOnSameLine() ?? Token.Missing(TokenKind.Identifier, next.Location);
                return new NameValuePragmaExpressionSyntax(first, next, ParsePragmaExpr(valTok));
            }
            _scratchTokens.Push(next);
        }
        return new SimplePragmaExpressionSyntax(first);
    }

    // --- Macro Expansion ---

    // Directives of Verilog-XL and tools like it. They concern netlists, fault simulation or speed, never a result,
    // and Verilator skips them too.
    private static readonly HashSet<string> s_otherToolDirectives = new(StringComparer.Ordinal)
    {
        "accelerate", "noaccelerate", "autoexpand_vectornets", "expand_vectornets", "noexpand_vectornets",
        "suppress_faults", "nosuppress_faults", "enable_portfaults", "disable_portfaults",
        "remove_gatenames", "noremove_gatenames", "remove_netnames", "noremove_netnames",
        "portcoerce", "inline", "protect", "endprotect", "uselib", "verilog",
    };

    private SourceLocation _outerUsage = SourceLocation.NoLocation;

    private void HandleMacroUsage(Token directive)
    {
        var loc = directive.Location;
        string rawName = directive.RawText.TrimStart('`');
        string name = rawName.StartsWith('\\') ? rawName[1..] : rawName;

        if (!_macros.TryGetValue(name, out var def))
        {
            if (HandleSystemCBlock(name)) return;
            if (s_otherToolDirectives.Contains(name))
            {
                // `uselib names libraries on the rest of its line.
                var text = new System.Text.StringBuilder(directive.RawText);
                if (name == "uselib")
                    while (NextRawOnSameLine() is { Kind: not TokenKind.EndOfFile } operand) text.Append(operand.ToFullString());
                _pendingTrivia.AddRange(directive.TriviaList);
                _pendingTrivia.Add(Trivia.FromText(TriviaKind.SkippedTokens, text.ToString()));
                return;
            }
            _diagnostics.Add(DiagCode.UnknownDirective, loc).AddArg(name);
            PushDirectiveTrivia(new MacroUsageSyntax(directive, null));
            return;
        }

        // The current input line (22.13) is where the source uses the outermost macro,
        // not the line that defines its text.
        bool nested = _activeMacros.Count > 0;
        if (def.IsIntrinsic)
        {
            var inputLoc = nested ? _outerUsage : loc;
            PushDirectiveTrivia(new MacroUsageSyntax(directive, null));
            var expBuf = _sourceManager.CreateExpansionSource(loc, new SourceRange(loc, loc.Add(name.Length + 1)), name, false);
            var expLoc = new SourceLocation(expBuf, 0);
            Token tok;
            if (name == "__FILE__")
            {
                // The path becomes a string literal, so its backslashes need escaping.
                string fname = _sourceManager.GetFileName(inputLoc);
                string literal = fname.Replace("\\", "\\\\");
                tok = new Token(TokenKind.StringLiteral, $"\"{literal}\"", expLoc, [], value: new TextTokenValue(fname));
            }
            else
            {
                int line = _sourceManager.GetLineNumber(inputLoc);
                tok = new Token(TokenKind.IntegerLiteral, line.ToString(), expLoc, [], value: new IntTokenValue(SVInt.FromUInt64(32, (ulong)line, true)));
            }
            _expansionStack.Push(new ExpansionFrame(name, [tok]));
            return;
        }

        if (!nested) _outerUsage = loc;
        if (_activeMacros.Contains(name))
        {
            _diagnostics.Add(DiagCode.RecursiveMacro, loc).AddArg(name);
            PushDirectiveTrivia(new MacroUsageSyntax(directive, null));
            return;
        }

        MacroActualArgumentListSyntax? actualSyntax = null;
        List<IReadOnlyList<Token>> actualValues = [];
        var endLoc = loc.Add(directive.RawText.Length);

        if (def.FormalArgs is not null)
        {
            var firstTok = NextTokenForMacroCall();
            if (firstTok.Kind != TokenKind.OpenParenthesis)
            {
                _diagnostics.Add(DiagCode.ExpectedMacroArgs, firstTok.Location);
                if (_actualArgFloors.Count == 0 || firstTok.Kind != TokenKind.EndOfFile)
                    _scratchTokens.Push(firstTok);
                PushDirectiveTrivia(new MacroUsageSyntax(directive, null));
                return;
            }

            List<SyntaxElement<MacroActualArgumentSyntax>> argElems = [];
            List<Token> curToks = [];
            int pd = 0, bd = 0, kd = 0;
            Token closeParen;

            argLoop: while (true)
            {
                var tok = NextTokenForMacroCall();
                if (tok.Kind == TokenKind.EndOfFile)
                {
                    _diagnostics.Add(DiagCode.UnbalancedMacroArgDims, tok.Location).AddArg(")");
                    closeParen = Token.Missing(TokenKind.CloseParenthesis, tok.Location);
                    if (_actualArgFloors.Count == 0)
                        _scratchTokens.Push(tok);
                    break argLoop;
                }
                if (pd == 0 && bd == 0 && kd == 0)
                {
                    if (tok.Kind == TokenKind.CloseParenthesis)
                    {
                        if (curToks.Count > 0 || argElems.Count > 0)
                        {
                            Token[] actual = [.. curToks];
                            actualValues.Add(actual);
                            argElems.Add(new MacroActualArgumentSyntax(new TokenList(actual)));
                            curToks.Clear();
                        }
                        endLoc = tok.Range.End;
                        closeParen = tok;
                        break argLoop;
                    }
                    if (tok.Kind == TokenKind.Comma)
                    {
                        Token[] actual = [.. curToks];
                        actualValues.Add(actual);
                        argElems.Add(new MacroActualArgumentSyntax(new TokenList(actual)));
                        curToks.Clear();
                        argElems.Add(tok);
                        continue argLoop;
                    }
                }
                switch (tok.Kind)
                {
                    case TokenKind.OpenParenthesis: pd++; break;
                    case TokenKind.CloseParenthesis: pd = Math.Max(0, pd - 1); break;
                    case TokenKind.OpenBrace or TokenKind.ApostropheOpenBrace: bd++; break;
                    case TokenKind.CloseBrace: bd = Math.Max(0, bd - 1); break;
                    case TokenKind.OpenBracket: kd++; break;
                    case TokenKind.CloseBracket: kd = Math.Max(0, kd - 1); break;
                }
                curToks.Add(tok);
            }

            actualSyntax = new MacroActualArgumentListSyntax(firstTok, new SeparatedSyntaxList<MacroActualArgumentSyntax>(argElems), closeParen);
            if (actualValues.Count > def.FormalArgs.Count)
                _diagnostics.Add(DiagCode.TooManyActualMacroArgs, loc);
        }

        PushDirectiveTrivia(new MacroUsageSyntax(directive, actualSyntax));

        if (def.FormalArgs is not null)
        {
            for (int i = 0; i < actualValues.Count; i++)
            {
                var av = actualValues[i];
                bool hasMacroCall = false;
                for (int j = 0; j < av.Count; j++)
                {
                    if (av[j].Kind == TokenKind.Directive && av[j].DirectiveKind == SyntaxKind.MacroUsage)
                    {
                        hasMacroCall = true;
                        break;
                    }
                }
                if (hasMacroCall)
                    actualValues[i] = ExpandActualArg(av);
            }
        }

        // Filled after the actual arguments have expanded, and read only while this body's
        // own tokens are substituted, so nested expansions can share one map.
        var argMap = _macroArgs;
        argMap.Clear();
        if (def.FormalArgs is not null)
        {
            for (int i = 0; i < def.FormalArgs.Count; i++)
            {
                var f = def.FormalArgs[i];
                IReadOnlyList<Token> supplied = i < actualValues.Count ? actualValues[i] : [];
                argMap[f.Name] = supplied.Count > 0 ? supplied : (f.DefaultTokens ?? []);
            }
        }

        var expBuffer = _sourceManager.CreateExpansionSource(def.Location, new SourceRange(loc, endLoc), name, false);
        List<Token> expanded;
        _activeMacros.Add(name);
        try
        {
            expanded = ExpandMacroBody(def.Body, argMap, expBuffer);
        }
        finally
        {
            _activeMacros.Remove(name);
        }
        if (expanded.Count > 0 || def.TrailingComments is not null)
        {
            _activeMacros.Add(name);
            _expansionStack.Push(new ExpansionFrame(name, expanded, def.TrailingComments));
        }
    }

    /// <summary>
    /// Keeps the C++ between a `systemc_* directive and the `verilog that ends it. The block is
    /// opaque, so nothing in it is lexed or expanded.
    /// </summary>
    private bool HandleSystemCBlock(string name)
    {
        if (_options.Metacomments is not { } sink || _scratchTokens.Count > 0 || PeekExpansionToken() is not null
            || !_lexerStack.TryPeek(out var lexer))
            return false;
        if (name == "verilog") return true;
        if (name is not ("systemc_header" or "systemc_header_post" or "systemc_interface" or "systemc_implementation"
            or "systemc_imp_header" or "systemc_ctor" or "systemc_dtor"))
            return false;
        string text = lexer.LexRawUntilDirective("verilog");
        sink.Add(name["systemc_".Length..], text);
        _pendingTrivia.Add(Trivia.FromText(TriviaKind.DisabledText, "`" + name + text));
        return true;
    }

    private Token NextTokenForMacroCall()
    {
        if (_scratchTokens.Count > 0) return _scratchTokens.Pop();
        if (_actualArgFloors.Count > 0)
        {
            int floor = _actualArgFloors[^1];
            while (_expansionStack.Count > floor + 1 || (_expansionStack.Count == floor + 1 && _expansionStack.Peek().Index < _expansionStack.Peek().Tokens.Count))
            {
                var frame = _expansionStack.Peek();
                if (frame.Index < frame.Tokens.Count)
                    return frame.Tokens[frame.Index++];
                if (!string.IsNullOrEmpty(frame.MacroName))
                    _activeMacros.Remove(frame.MacroName);
                _expansionStack.Pop();
            }
            return new Token(TokenKind.EndOfFile, "", SourceLocation.NoLocation, []);
        }
        return NextFromExpansion() ?? NextRawToken();
    }

    // The text of a macro starts without a space, so one that stands before its use goes to the first token of the text.
    // It counts between `" and `".
    private static Trivia[] SpaceBefore(Token usage) =>
        Array.FindAll(usage.TriviaList, static t => t.Kind is TriviaKind.Whitespace or TriviaKind.EndOfLine);

    private static void AddExpanded(List<Token> result, Token token, ref Trivia[] space)
    {
        if (space.Length > 0)
        {
            if (result.Count == 0 || result[^1].Kind != TokenKind.MacroPaste) token = token.WithTrivia([.. space, .. token.TriviaList]);
            space = [];
        }
        result.Add(token);
    }

    private List<Token> ExpandActualArg(IReadOnlyList<Token> argToks)
    {
        int savedDepth = _expansionStack.Count;
        _expansionStack.Push(new ExpansionFrame("", argToks));
        _actualArgFloors.Add(savedDepth);
        try
        {
        List<Token> result = [];
        Trivia[] space = [];
        while (_expansionStack.Count > savedDepth)
        {
            var frame = _expansionStack.Peek();
            if (frame.Index >= frame.Tokens.Count)
            {
                if (!string.IsNullOrEmpty(frame.MacroName))
                    _activeMacros.Remove(frame.MacroName);
                _expansionStack.Pop();
                continue;
            }
            var tok = frame.Tokens[frame.Index++];
            if (tok.Kind == TokenKind.Directive && tok.DirectiveKind == SyntaxKind.MacroUsage)
            {
                string rawName = tok.RawText.TrimStart('`');
                string mname = rawName.StartsWith('\\') ? rawName[1..] : rawName;
                if (IsMacroDefined(mname))
                {
                    space = [.. space, .. SpaceBefore(tok)];
                    HandleMacroUsage(tok);
                    continue;
                }
            }
            AddExpanded(result, tok, ref space);
        }
        return result;
        }
        finally
        {
            _actualArgFloors.RemoveAt(_actualArgFloors.Count - 1);
        }
    }

    private List<Token> ExpandMacroTokensPass(List<Token> inputToks)
    {
        int savedDepth = _expansionStack.Count;
        var rootFrame = new ExpansionFrame("", inputToks);
        _expansionStack.Push(rootFrame);
        _actualArgFloors.Add(savedDepth);
        try
        {
            List<Token> result = [with(capacity: inputToks.Count)];
            TokenKind? quoteCloseKind = null;
            Trivia[] space = [];
            bool inDefineLine = false;
            bool skipDirectiveTarget = false;
            while (_expansionStack.Count > savedDepth)
            {
                var frame = _expansionStack.Peek();
                if (frame.Index >= frame.Tokens.Count)
                {
                    if (!string.IsNullOrEmpty(frame.MacroName))
                        _activeMacros.Remove(frame.MacroName);
                    _expansionStack.Pop();
                    continue;
                }
                var tok = frame.Tokens[frame.Index++];
                bool inRoot = ReferenceEquals(frame, rootFrame);
                if (inRoot)
                {
                    if (inDefineLine)
                    {
                        foreach (var tr in tok.TriviaList)
                        {
                            if (tr.Kind == TriviaKind.EndOfLine)
                            {
                                inDefineLine = false;
                                break;
                            }
                        }
                    }
                    if (quoteCloseKind is TokenKind qk)
                    {
                        if (tok.Kind == qk) quoteCloseKind = null;
                        // Macros are expanded between `" and `" too (22.5.1). One that is being expanded stays as text.
                        if (tok.Kind != TokenKind.Directive || tok.DirectiveKind != SyntaxKind.MacroUsage ||
                            _activeMacros.Contains(tok.RawText.TrimStart('`').TrimStart('\\')))
                        {
                            AddExpanded(result, tok, ref space);
                            continue;
                        }
                    }
                    else if (tok.Kind is TokenKind.MacroQuote or TokenKind.MacroTripleQuote)
                    {
                        quoteCloseKind = tok.Kind;
                        AddExpanded(result, tok, ref space);
                        continue;
                    }
                    if (skipDirectiveTarget)
                    {
                        skipDirectiveTarget = false;
                        AddExpanded(result, tok, ref space);
                        continue;
                    }
                    if (tok.Kind == TokenKind.Directive && tok.DirectiveKind != SyntaxKind.MacroUsage)
                    {
                        if (tok.DirectiveKind == SyntaxKind.DefineDirective)
                            inDefineLine = true;
                        else if (tok.DirectiveKind is SyntaxKind.UndefDirective or SyntaxKind.IfDefDirective
                            or SyntaxKind.IfNDefDirective or SyntaxKind.ElsIfDirective)
                            skipDirectiveTarget = true;
                        AddExpanded(result, tok, ref space);
                        continue;
                    }
                }
                if (!inDefineLine && tok.Kind == TokenKind.Directive && tok.DirectiveKind == SyntaxKind.MacroUsage)
                {
                    string rawName = tok.RawText.TrimStart('`');
                    string mname = rawName.StartsWith('\\') ? rawName[1..] : rawName;
                    if (IsMacroDefined(mname))
                    {
                        bool alreadyActive = _activeMacros.Contains(mname);
                        int depthBefore = _expansionStack.Count;
                        HandleMacroUsage(tok);
                        if (!alreadyActive && _expansionStack.Count == depthBefore)
                            AddExpanded(result, new Token(TokenKind.EmptyMacroArgument, string.Empty, tok.Location, tok.TriviaList), ref space);
                        else
                            space = [.. space, .. SpaceBefore(tok)];
                        continue;
                    }
                }
                AddExpanded(result, tok, ref space);
            }
            return result;
        }
        finally
        {
            _actualArgFloors.RemoveAt(_actualArgFloors.Count - 1);
        }
    }

    private List<Token> ExpandMacroBody(IReadOnlyList<Token> body, Dictionary<string, IReadOnlyList<Token>> argMap, BufferID expBuf)
    {
        var kv = CurrentKeywordVersion;
        int argTokens = 0;
        foreach (var arg in argMap.Values) argTokens += arg.Count;
        List<Token> substituted = [with(capacity: body.Count + argTokens)];

        static void AppendArgTokens(List<Token> dst, IReadOnlyList<Token> replacement, Token origTok, bool emptyMarkerIfZero)
        {
            if (replacement.Count == 0)
            {
                if (emptyMarkerIfZero)
                    dst.Add(new Token(TokenKind.EmptyMacroArgument, "", origTok.Location, origTok.TriviaList));
                return;
            }
            for (int j = 0; j < replacement.Count; j++)
            {
                if (j == 0)
                {
                    dst.Add(replacement[j].WithTrivia(origTok.TriviaList));
                }
                else
                {
                    var rt = replacement[j];
                    bool hasEol = false;
                    foreach (var tr in rt.TriviaList)
                        if (tr.Kind == TriviaKind.EndOfLine) { hasEol = true; break; }
                    if (hasEol)
                    {
                        var newTr = new Trivia[rt.TriviaList.Length];
                        for (int ti = 0; ti < rt.TriviaList.Length; ti++)
                        {
                            newTr[ti] = rt.TriviaList[ti].Kind == TriviaKind.EndOfLine
                                ? Trivia.FromText(TriviaKind.Whitespace, " ")
                                : rt.TriviaList[ti];
                        }
                        dst.Add(rt.WithTrivia(newTr));
                    }
                    else
                    {
                        dst.Add(rt);
                    }
                }
            }
        }

        // Pass 1: substitute formal args (preserving `"..."` and `` for subsequent expansion & pasting)
        TokenKind? quoteKind1 = null;
        for (int i = 0; i < body.Count;)
        {
            var tok = body[i];
            if (quoteKind1 is null && tok.Kind is TokenKind.MacroQuote or TokenKind.MacroTripleQuote)
            {
                quoteKind1 = tok.Kind;
                substituted.Add(tok);
                i++;
                continue;
            }
            if (quoteKind1 is TokenKind qk && tok.Kind == qk)
            {
                quoteKind1 = null;
                substituted.Add(tok);
                i++;
                continue;
            }

            if (tok.Kind == TokenKind.Directive && tok.DirectiveKind == SyntaxKind.MacroUsage)
            {
                string dname = tok.RawText.TrimStart('`');
                if (argMap.TryGetValue(dname, out var drep) && drep.Count > 0)
                {
                    string combined = "`" + drep[0].RawText;
                    var dkind = LexerFacts.GetDirectiveKind(
                        combined.AsSpan(1), _options.LexerOptions.EnableLegacyProtect);
                    substituted.Add(new Token(TokenKind.Directive, combined, tok.Location, tok.TriviaList,
                        isMissing: false, value: new DirectiveTokenValue(dkind)));
                    for (int j = 1; j < drep.Count; j++)
                        substituted.Add(drep[j]);
                    i++;
                    continue;
                }
            }

            if ((tok.Kind == TokenKind.Identifier || LexerFacts.IsKeyword(tok.Kind))
                && argMap.TryGetValue(tok.ValueText, out var replacement))
            {
                AppendArgTokens(substituted, replacement, tok, emptyMarkerIfZero: quoteKind1 is null);
            }
            else
            {
                substituted.Add(tok);
            }
            i++;
        }

        argMap.Clear();

        // Pass 1.5: expand defined macro calls in the body before token pasting (undefined `NAME stays intact)
        bool hasMacroUsage = false;
        for (int s = 0; s < substituted.Count; s++)
        {
            var st = substituted[s];
            if (st.Kind == TokenKind.Directive && st.DirectiveKind == SyntaxKind.MacroUsage)
            {
                string rawName = st.RawText.TrimStart('`');
                string mname = rawName.StartsWith('\\') ? rawName[1..] : rawName;
                if (IsMacroDefined(mname))
                {
                    hasMacroUsage = true;
                    break;
                }
            }
        }
        List<Token> expandedBody = hasMacroUsage ? ExpandMacroTokensPass(substituted) : substituted;

        // Most bodies have nothing to paste or stringify, so those passes would only copy the list.
        bool hasPaste = false;
        foreach (var t in expandedBody)
            if (t.Kind == TokenKind.MacroPaste) { hasPaste = true; break; }
        var pasted = hasPaste ? PasteTokens(expandedBody, kv) : expandedBody;
        bool hasQuote = false;
        foreach (var t in pasted)
            if (t.Kind is TokenKind.MacroQuote or TokenKind.MacroTripleQuote) { hasQuote = true; break; }
        var stringified = hasQuote ? StringifyQuotes(pasted) : pasted;

        // Pass 3: strip empty markers and relocate into expansion buffer
        List<Token> output = [with(capacity: stringified.Count)];
        int offset = 0;
        List<Trivia>? carry = null;
        foreach (var tok in stringified)
        {
            var trivia = tok.TriviaList;
            if (tok.Kind == TokenKind.EmptyMacroArgument)
            {
                if (trivia.Length > 0) (carry ??= []).AddRange(trivia);
                continue;
            }
            if (carry is { Count: > 0 })
            {
                trivia = [.. carry, .. trivia];
                carry.Clear();
            }
            if (output.Count == 0 && Array.Exists(trivia, static t => t.Kind == TriviaKind.Whitespace))
                trivia = Array.TrueForAll(trivia, static t => t.Kind == TriviaKind.Whitespace)
                    ? Trivia.EmptyArray
                    : Trivia.MakeArray([.. trivia.Where(static t => t.Kind != TriviaKind.Whitespace)]);
            output.Add(tok.WithLocationAndTrivia(new SourceLocation(expBuf, offset), trivia));
            offset += Math.Max(1, tok.RawText.Length);
        }
        return output;
    }

    // Pass 2: token pasting (``) outside `"..."`
    private List<Token> PasteTokens(List<Token> expandedBody, KeywordVersion kv)
    {
        List<Token> pasted = [with(capacity: expandedBody.Count)];
        TokenKind? quoteKind2 = null;
        for (int k = 0; k < expandedBody.Count;)
        {
            var curTok = expandedBody[k];
            if (quoteKind2 is null && curTok.Kind is TokenKind.MacroQuote or TokenKind.MacroTripleQuote)
            {
                quoteKind2 = curTok.Kind;
                pasted.Add(curTok);
                k++;
                continue;
            }
            if (quoteKind2 is TokenKind qk2 && curTok.Kind == qk2)
            {
                quoteKind2 = null;
                pasted.Add(curTok);
                k++;
                continue;
            }
            if (quoteKind2 is not null)
            {
                if (curTok.Kind == TokenKind.MacroPaste) { k++; continue; }
                pasted.Add(expandedBody[k++]);
                continue;
            }
            if (curTok.Kind == TokenKind.MacroPaste)
            {
                // IEEE 1800-2023 22.5.1: `` adds no white space, but it doesn't remove any
                // either. Tokens with white space between them stay apart.
                List<Trivia>? gap = null;
                while (k < expandedBody.Count &&
                       expandedBody[k].Kind is TokenKind.EmptyMacroArgument or TokenKind.MacroPaste)
                {
                    if (expandedBody[k].TriviaList.Length > 0) (gap ??= []).AddRange(expandedBody[k].TriviaList);
                    k++;
                }
                if (k < expandedBody.Count)
                {
                    var right = expandedBody[k++];
                    static bool IsIdentChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '$';
                    string? combinedRight = null;
                    while (k < expandedBody.Count)
                    {
                        var nextT = expandedBody[k];
                        if (nextT.TriviaList.Length > 0 ||
                            nextT.Kind is TokenKind.MacroPaste or TokenKind.EmptyMacroArgument or TokenKind.EndOfFile)
                            break;
                        string curTxt = combinedRight ?? right.RawText;
                        if (curTxt.Length > 0 && nextT.RawText.Length > 0 &&
                            IsIdentChar(curTxt[^1]) && IsIdentChar(nextT.RawText[0]))
                        {
                            combinedRight ??= right.RawText;
                            combinedRight += nextT.RawText;
                            k++;
                        }
                        else
                        {
                            break;
                        }
                    }
                    if (combinedRight is not null)
                        right = new Token(TokenKind.Identifier, combinedRight, right.Location, right.TriviaList);
                    while (pasted.Count > 0 && pasted[^1].Kind == TokenKind.EmptyMacroArgument)
                    {
                        if (pasted[^1].TriviaList.Length > 0) (gap ??= []).InsertRange(0, pasted[^1].TriviaList);
                        pasted.RemoveAt(pasted.Count - 1);
                    }
                    if (gap is not null) right = right.WithTrivia([.. gap, .. right.TriviaList]);
                    if (pasted.Count > 0 && right.TriviaList.Length > 0)
                        pasted.Add(right);
                    else if (pasted.Count > 0)
                    {
                        var left = pasted[^1];
                        pasted.RemoveAt(pasted.Count - 1);
                        if (left.Kind == TokenKind.Slash && right.Kind == TokenKind.Star)
                        {
                            var sb = new System.Text.StringBuilder("/*");
                            while (k < expandedBody.Count)
                            {
                                var cur = expandedBody[k++];
                                if (cur.Kind == TokenKind.Star)
                                {
                                    int next = k;
                                    while (next < expandedBody.Count &&
                                           expandedBody[next].Kind is TokenKind.MacroPaste or TokenKind.EmptyMacroArgument)
                                        next++;
                                    if (next < expandedBody.Count && expandedBody[next].Kind == TokenKind.Slash)
                                    {
                                        sb.Append("*/");
                                        k = next + 1;
                                        break;
                                    }
                                }
                                if (cur.Kind is not (TokenKind.MacroPaste or TokenKind.EmptyMacroArgument))
                                {
                                    foreach (var tr in cur.TriviaList) sb.Append(tr.RawText);
                                    sb.Append(cur.RawText);
                                }
                            }
                            var commentTrivia = new Trivia[left.TriviaList.Length + 1];
                            Array.Copy(left.TriviaList, commentTrivia, left.TriviaList.Length);
                            commentTrivia[^1] = Trivia.FromText(TriviaKind.BlockComment, sb.ToString());
                            pasted.Add(new Token(TokenKind.EmptyMacroArgument, string.Empty, left.Location, commentTrivia));
                            continue;
                        }
                        if (left.Kind == TokenKind.Slash && right.Kind == TokenKind.Slash)
                        {
                            var sb = new System.Text.StringBuilder("//");
                            while (k < expandedBody.Count)
                            {
                                bool hasEol = false;
                                foreach (var tr in expandedBody[k].TriviaList)
                                    if (tr.Kind == TriviaKind.EndOfLine) { hasEol = true; break; }
                                if (hasEol) break;
                                var cur = expandedBody[k++];
                                if (cur.Kind is not (TokenKind.MacroPaste or TokenKind.EmptyMacroArgument))
                                {
                                    foreach (var tr in cur.TriviaList) sb.Append(tr.RawText);
                                    sb.Append(cur.RawText);
                                }
                            }
                            var commentTrivia = new Trivia[left.TriviaList.Length + 1];
                            Array.Copy(left.TriviaList, commentTrivia, left.TriviaList.Length);
                            commentTrivia[^1] = Trivia.FromText(TriviaKind.LineComment, sb.ToString());
                            pasted.Add(new Token(TokenKind.EmptyMacroArgument, string.Empty, left.Location, commentTrivia));
                            continue;
                        }
                        List<Token> joined = [];
                        if (Lexer.ConcatenateTokens(_options.LexerOptions, kv, left, right, joined))
                            pasted.AddRange(joined);
                        else { pasted.Add(left); pasted.Add(right); }
                    }
                    else pasted.Add(right);
                }
                continue;
            }
            pasted.Add(expandedBody[k++]);
        }

        return pasted;
    }

    // Pass 2.5: evaluate `" ... `" and `""" ... `""" macro stringify delimiters
    private List<Token> StringifyQuotes(List<Token> pasted)
    {
        List<Token> stringified = [with(capacity: pasted.Count)];
        for (int q = 0; q < pasted.Count;)
        {
            var pt = pasted[q];
            if (pt.Kind is TokenKind.MacroQuote or TokenKind.MacroTripleQuote)
            {
                var closeKind = pt.Kind;
                q++;
                List<Token> strBody = [];
                Token? endTok = null;
                while (q < pasted.Count)
                {
                    if (pasted[q].Kind == closeKind) { endTok = pasted[q++]; break; }
                    var cur = pasted[q++];
                    if (cur.Kind is TokenKind.MacroPaste or TokenKind.EmptyMacroArgument) continue;
                    strBody.Add(cur);
                }
                stringified.Add(Lexer.Stringify(_options.LexerOptions, pt, strBody, endTok));
                continue;
            }
            stringified.Add(pt);
            q++;
        }
        return stringified;
    }
}
