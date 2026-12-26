using Vfe.Diagnostics;
using Vfe.Syntax;

namespace Vfe.Parsing;

public sealed partial class Parser
{
    public StatementSyntax ParseStatement()
    {
        if (!Base.EnterRecursion())
        {
            return new EmptyStatementSyntax(
                null,
                SyntaxList<AttributeInstanceSyntax>.Empty,
                Token.Missing(TokenKind.Semicolon, Base.Peek().Location));
        }

        var label = ParseNamedLabel();
        var attributes = ParseAttributes();
        var stmt = ParseStatementInner(label, attributes);
        Base.LeaveRecursion();
        return stmt;
    }

    private StatementSyntax ParseStatementInner(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes)
    {
        Token uniqueOrPriority = Base.PeekKind() is TokenKind.UniqueKeyword or TokenKind.Unique0Keyword or TokenKind.PriorityKeyword
            ? Base.Consume()
            : Token.Empty;

        return Base.PeekKind() switch
        {
            TokenKind.Semicolon => new EmptyStatementSyntax(label, attributes, Base.Consume()),
            TokenKind.BeginKeyword => ParseBlockStatement(label, attributes, isSequential: true),
            TokenKind.ForkKeyword => ParseBlockStatement(label, attributes, isSequential: false),
            TokenKind.IfKeyword => ParseConditionalStatement(label, attributes, uniqueOrPriority),
            TokenKind.CaseKeyword or TokenKind.CaseXKeyword or TokenKind.CaseZKeyword =>
                ParseCaseStatement(label, attributes, uniqueOrPriority),
            TokenKind.ForKeyword => ParseForStatement(label, attributes),
            TokenKind.ForeachKeyword => ParseForeachStatement(label, attributes),
            TokenKind.WhileKeyword or TokenKind.RepeatKeyword => ParseLoopStatement(label, attributes),
            TokenKind.DoKeyword => ParseDoWhileStatement(label, attributes),
            TokenKind.ForeverKeyword => new ForeverStatementSyntax(label, attributes, Base.Consume(), ParseStatement()),
            TokenKind.ReturnKeyword => ParseReturnStatement(label, attributes),
            TokenKind.BreakKeyword or TokenKind.ContinueKeyword =>
                new JumpStatementSyntax(label, attributes, Base.Consume(), Base.Expect(TokenKind.Semicolon)),
            TokenKind.DisableKeyword => ParseDisableStatement(label, attributes),
            TokenKind.WaitKeyword => ParseWaitStatement(label, attributes),
            TokenKind.WaitOrderKeyword => ParseWaitOrderStatement(label, attributes),
            TokenKind.AssignKeyword or TokenKind.ForceKeyword => ParseProceduralAssignStatement(label, attributes),
            TokenKind.DeassignKeyword or TokenKind.ReleaseKeyword => ParseProceduralDeassignStatement(label, attributes),
            TokenKind.MinusArrow or TokenKind.MinusDoubleArrow => ParseEventTriggerStatement(label, attributes),
            TokenKind.Hash or TokenKind.DoubleHash or TokenKind.At =>
                new TimingControlStatementSyntax(label, attributes, ParseTimingControl(), ParseStatement()),
            TokenKind.VoidKeyword when Base.PeekKindAt(1) == TokenKind.Apostrophe =>
                new VoidCastedCallStatementSyntax(
                    label, attributes, Base.Consume(), Base.Consume(),
                    Base.Expect(TokenKind.OpenParenthesis),
                    ParseExpressionOrAssignment(),
                    Base.Expect(TokenKind.CloseParenthesis),
                    Base.Expect(TokenKind.Semicolon)),
            TokenKind.AssertKeyword or TokenKind.AssumeKeyword or TokenKind.CoverKeyword
                or TokenKind.RestrictKeyword or TokenKind.ExpectKeyword =>
                ParseAssertionStatement(label, attributes),
            TokenKind.RandCaseKeyword => ParseRandCaseStatement(label, attributes),
            TokenKind.RandSequenceKeyword => ParseRandSequenceStatement(label, attributes),
            _ when IsHierarchyInstantiation(0) || IsScopedCheckerInstantiation(0) =>
                new CheckerInstanceStatementSyntax(label, attributes, ParseCheckerInstantiation(SyntaxList<AttributeInstanceSyntax>.Empty)),
            _ => new ExpressionStatementSyntax(label, attributes, ParseExpressionOrAssignment(), Base.Expect(TokenKind.Semicolon)),
        };
    }

    private ReturnStatementSyntax ParseReturnStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Consume();
        ExpressionSyntax? val = Base.PeekKind() == TokenKind.Semicolon ? null : ParseExpression();
        var semi = Base.Expect(TokenKind.Semicolon);
        return new ReturnStatementSyntax(label, attributes, kw, val, semi);
    }

    private ProceduralAssignStatementSyntax ParseProceduralAssignStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Consume();
        var kind = kw.Kind == TokenKind.AssignKeyword ? SyntaxKind.ProceduralAssignStatement : SyntaxKind.ProceduralForceStatement;
        return new ProceduralAssignStatementSyntax(kind, label, attributes, kw, ParseExpressionOrAssignment(), Base.Expect(TokenKind.Semicolon));
    }

    private ProceduralDeassignStatementSyntax ParseProceduralDeassignStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Consume();
        var kind = kw.Kind == TokenKind.DeassignKeyword ? SyntaxKind.ProceduralDeassignStatement : SyntaxKind.ProceduralReleaseStatement;
        return new ProceduralDeassignStatementSyntax(kind, label, attributes, kw, ParseExpression(), Base.Expect(TokenKind.Semicolon));
    }

    private EventTriggerStatementSyntax ParseEventTriggerStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var trigger = Base.Consume();
        var kind = trigger.Kind == TokenKind.MinusArrow
            ? SyntaxKind.BlockingEventTriggerStatement
            : SyntaxKind.NonblockingEventTriggerStatement;
        TimingControlSyntax? timing = kind == SyntaxKind.NonblockingEventTriggerStatement
            && SyntaxFacts.IsPossibleDelayOrEventControl(Base.PeekKind())
            ? ParseTimingControl()
            : null;
        return new EventTriggerStatementSyntax(kind, label, attributes, trigger, timing, ParseExpression(), Base.Expect(TokenKind.Semicolon));
    }

    public SyntaxList<SyntaxNode> ParseBlockItems(Func<TokenKind, bool> isEnd)
    {
        List<SyntaxNode> items = [];
        while (!Base.IsAtEnd && !isEnd(Base.PeekKind()))
            items.Add(ParseBlockItem());
        return new SyntaxList<SyntaxNode>(items);
    }

    private SyntaxNode ParseBlockItem()
    {
        var k = Base.PeekKind();
        switch (k)
        {
            case TokenKind.ParameterKeyword or TokenKind.LocalParamKeyword:
                return ParseParameterDeclarationStatement(SyntaxList<AttributeInstanceSyntax>.Empty);
            case TokenKind.TypedefKeyword:
                return ParseTypedefDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty);
            case TokenKind.NetTypeKeyword:
                return ParseNetTypeDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty);
            case TokenKind.ImportKeyword:
                return ParsePackageImportDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty);
            case TokenKind.LetKeyword:
                return ParseLetDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty);
            case TokenKind.ConstKeyword when Base.PeekKindAt(1) == TokenKind.RefKeyword:
                return ParsePortDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty);
        }

        if (IsVariableDeclaration())
            return ParseDataDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty);

        if (k == TokenKind.OpenParenthesis && Base.PeekKindAt(1) == TokenKind.Star)
        {
            var attrs = ParseAttributes();
            return IsVariableDeclaration() ? ParseDataDeclaration(attrs) : ParseStatementInner(null, attrs);
        }

        if (!SyntaxFacts.IsPossibleStatement(k))
        {
            var loc = Base.Peek().Location;
            Base.AddDiag(DiagCode.ExpectedStatement, loc);
            Base.SkipToken();
            return new EmptyStatementSyntax(null, SyntaxList<AttributeInstanceSyntax>.Empty, Token.Missing(TokenKind.Semicolon, loc));
        }

        return ParseStatement();
    }

    private BlockStatementSyntax ParseBlockStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes, bool isSequential)
    {
        var begin = Base.Consume();
        var blockName = ParseNamedBlockClause();
        var items = isSequential
            ? ParseBlockItems(static k => k == TokenKind.EndKeyword)
            : ParseBlockItems(static k => k is TokenKind.JoinKeyword or TokenKind.JoinAnyKeyword or TokenKind.JoinNoneKeyword);
        Token end = isSequential
            ? Base.Expect(TokenKind.EndKeyword)
            : Base.PeekKind() is TokenKind.JoinKeyword or TokenKind.JoinAnyKeyword or TokenKind.JoinNoneKeyword
                ? Base.Consume()
                : Base.Expect(TokenKind.JoinKeyword);
        var endBlockName = ParseNamedBlockClause();
        return new BlockStatementSyntax(
            isSequential ? SyntaxKind.SequentialBlockStatement : SyntaxKind.ParallelBlockStatement,
            label, attributes, begin, blockName, items, end, endBlockName);
    }

    private ConditionalStatementSyntax ParseConditionalStatement(
        NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes, Token uniqueOrPriority)
    {
        var ifKw = Base.Expect(TokenKind.IfKeyword);
        var op = Base.Expect(TokenKind.OpenParenthesis);
        var predicate = ParseConditionalPredicate();
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        var stmt = ParseStatement();
        ElseClauseSyntax? elseClause = Base.PeekKind() == TokenKind.ElseKeyword
            ? new ElseClauseSyntax(Base.Consume(), ParseStatement())
            : null;
        return new ConditionalStatementSyntax(label, attributes, uniqueOrPriority, ifKw, op, predicate, cp, stmt, elseClause);
    }

    private CaseStatementSyntax ParseCaseStatement(
        NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes, Token uniqueOrPriority)
    {
        var caseKw = Base.Consume();
        var op = Base.Expect(TokenKind.OpenParenthesis);
        var expr = ParseExpression();
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        Token matchesOrInside = Base.PeekKind() is TokenKind.MatchesKeyword or TokenKind.InsideKeyword
            ? Base.Consume()
            : Token.Empty;
        bool isMatches = matchesOrInside.Kind == TokenKind.MatchesKeyword;
        bool isInside = matchesOrInside.Kind == TokenKind.InsideKeyword;

        List<CaseItemSyntax> items = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndCaseKeyword)
        {
            long before = Base.ConsumedCount;
            if (Base.PeekKind() == TokenKind.DefaultKeyword)
            {
                var defKw = Base.Consume();
                var colon = Base.ConsumeIfOrEmpty(TokenKind.Colon);
                items.Add(new DefaultCaseItemSyntax(defKw, colon, ParseStatement()));
            }
            else if (isMatches)
            {
                var pattern = ParsePattern();
                Token tripleAnd = Token.Empty;
                ExpressionSyntax? guard = null;
                if (Base.PeekKind() == TokenKind.TripleAnd)
                {
                    tripleAnd = Base.Consume();
                    guard = ParseExpression();
                }
                var colon = Base.Expect(TokenKind.Colon);
                items.Add(new PatternCaseItemSyntax(pattern, tripleAnd, guard, colon, ParseStatement()));
            }
            else
            {
                List<SyntaxElement<ExpressionSyntax>> exprs = [];
                while (!Base.IsAtEnd && Base.PeekKind() is not (TokenKind.Colon or TokenKind.EndCaseKeyword))
                {
                    exprs.Add(isInside ? WithBounds(ParseValueRangeElement()) : ParseExpression());
                    if (Base.ConsumeIf(TokenKind.Comma) is Token comma) exprs.Add(comma);
                    else break;
                }
                var colon = Base.Expect(TokenKind.Colon);
                items.Add(new StandardCaseItemSyntax(new SeparatedSyntaxList<ExpressionSyntax>(exprs), colon, ParseStatement()));
            }
            if (Base.ConsumedCount == before) Base.SkipToken();
        }
        var endcase = Base.Expect(TokenKind.EndCaseKeyword);
        return new CaseStatementSyntax(
            label, attributes, uniqueOrPriority, caseKw, op, expr, cp, matchesOrInside,
            new SyntaxList<CaseItemSyntax>(items), endcase);
    }

    private ForLoopStatementSyntax ParseForStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var forKw = Base.Expect(TokenKind.ForKeyword);
        var op = Base.Expect(TokenKind.OpenParenthesis);
        List<SyntaxElement<SyntaxNode>> initializers = [];
        if (Base.PeekKind() != TokenKind.Semicolon)
        {
            bool inVarDecl = false;
            while (!Base.IsAtEnd && Base.PeekKind() is not (TokenKind.Semicolon or TokenKind.CloseParenthesis))
            {
                if (Base.PeekKind() == TokenKind.VarKeyword || IsForVarDecl())
                {
                    inVarDecl = true;
                    var varKw = Base.ConsumeIfOrEmpty(TokenKind.VarKeyword);
                    var dt = ParseDataType(allowImplicit: false);
                    var decl = ParseDeclarator();
                    initializers.Add(new ForVariableDeclarationSyntax(varKw, dt, decl));
                }
                else if (inVarDecl)
                {
                    initializers.Add(new ForVariableDeclarationSyntax(Token.Empty, null, ParseDeclarator()));
                }
                else
                {
                    initializers.Add(ParseExpressionOrAssignment());
                }
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) initializers.Add(comma);
                else break;
            }
        }
        var semi1 = Base.Expect(TokenKind.Semicolon);
        ExpressionSyntax? stopExpr = Base.PeekKind() == TokenKind.Semicolon ? null : ParseExpression();
        var semi2 = Base.Expect(TokenKind.Semicolon);
        List<SyntaxElement<ExpressionSyntax>> steps = [];
        if (Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
            {
                steps.Add(ParseExpressionOrAssignment());
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) steps.Add(comma);
                else break;
            }
        }
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        var stmt = ParseStatement();
        return new ForLoopStatementSyntax(
            label, attributes, forKw, op,
            new SeparatedSyntaxList<SyntaxNode>(initializers), semi1, stopExpr, semi2,
            new SeparatedSyntaxList<ExpressionSyntax>(steps), cp, stmt);
    }

    private bool IsForVarDecl()
    {
        var k = Base.PeekKind();
        if (SyntaxFacts.GetIntegerType(k) != SyntaxKind.Unknown
            || SyntaxFacts.GetKeywordType(k) != SyntaxKind.Unknown
            || k is TokenKind.EnumKeyword or TokenKind.StructKeyword or TokenKind.UnionKeyword)
            return Base.PeekKindAt(1) != TokenKind.Apostrophe;
        if (k is TokenKind.Identifier or TokenKind.UnitSystemName && ScanQualifiedName(0) is int after)
            return Base.PeekKindAt(after) == TokenKind.Identifier;
        return false;
    }

    public ForeachLoopListSyntax ParseForeachLoopList()
    {
        var op = Base.Expect(TokenKind.OpenParenthesis);
        var arrayName = ParseName(NameOptions.Foreach);
        var ob = Base.Expect(TokenKind.OpenBracket);
        List<SyntaxElement<NameSyntax>> loopVars = [];
        if (Base.PeekKind() != TokenKind.CloseBracket)
        {
            while (Base.PeekKind() is not (TokenKind.CloseBracket or TokenKind.EndOfFile))
            {
                if (Base.PeekKind() == TokenKind.Comma)
                {
                    loopVars.Add(new EmptyIdentifierNameSyntax(Token.Empty));
                    loopVars.Add(Base.Consume());
                    if (Base.PeekKind() == TokenKind.CloseBracket)
                    {
                        loopVars.Add(new EmptyIdentifierNameSyntax(Token.Empty));
                        break;
                    }
                    continue;
                }
                loopVars.Add(new IdentifierNameSyntax(Base.Expect(TokenKind.Identifier)));
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma)
                {
                    loopVars.Add(comma);
                    if (Base.PeekKind() == TokenKind.CloseBracket)
                    {
                        loopVars.Add(new EmptyIdentifierNameSyntax(Token.Empty));
                        break;
                    }
                }
                else break;
            }
        }
        var cb = Base.Expect(TokenKind.CloseBracket);
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        return new ForeachLoopListSyntax(op, arrayName, ob, new SeparatedSyntaxList<NameSyntax>(loopVars), cb, cp);
    }

    private ForeachLoopStatementSyntax ParseForeachStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes) =>
        new(label, attributes, Base.Expect(TokenKind.ForeachKeyword), ParseForeachLoopList(), ParseStatement());

    private LoopStatementSyntax ParseLoopStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes) =>
        new(label, attributes, Base.Consume(), Base.Expect(TokenKind.OpenParenthesis), ParseExpression(),
            Base.Expect(TokenKind.CloseParenthesis), ParseStatement());

    private DoWhileStatementSyntax ParseDoWhileStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes) =>
        new(label, attributes, Base.Expect(TokenKind.DoKeyword), ParseStatement(),
            Base.Expect(TokenKind.WhileKeyword), Base.Expect(TokenKind.OpenParenthesis), ParseExpression(),
            Base.Expect(TokenKind.CloseParenthesis), Base.Expect(TokenKind.Semicolon));

    private StatementSyntax ParseDisableStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var disable = Base.Expect(TokenKind.DisableKeyword);
        if (Base.PeekKind() == TokenKind.ForkKeyword)
            return new DisableForkStatementSyntax(label, attributes, disable, Base.Consume(), Base.Expect(TokenKind.Semicolon));
        return new DisableStatementSyntax(label, attributes, disable, ParseName(), Base.Expect(TokenKind.Semicolon));
    }

    private StatementSyntax ParseWaitStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var wait = Base.Expect(TokenKind.WaitKeyword);
        if (Base.PeekKind() == TokenKind.ForkKeyword)
            return new WaitForkStatementSyntax(label, attributes, wait, Base.Consume(), Base.Expect(TokenKind.Semicolon));
        return new WaitStatementSyntax(
            label, attributes, wait, Base.Expect(TokenKind.OpenParenthesis), ParseExpression(),
            Base.Expect(TokenKind.CloseParenthesis), ParseStatement());
    }

    private WaitOrderStatementSyntax ParseWaitOrderStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var waitOrder = Base.Expect(TokenKind.WaitOrderKeyword);
        var op = Base.Expect(TokenKind.OpenParenthesis);
        List<SyntaxElement<NameSyntax>> names = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            names.Add(ParseName());
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) names.Add(comma);
            else break;
        }
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        return new WaitOrderStatementSyntax(label, attributes, waitOrder, op, new SeparatedSyntaxList<NameSyntax>(names), cp, ParseActionBlock());
    }

    public ActionBlockSyntax ParseActionBlock()
    {
        if (Base.PeekKind() == TokenKind.ElseKeyword)
            return new ActionBlockSyntax(null, new ElseClauseSyntax(Base.Consume(), ParseStatement()));
        var stmt = ParseStatement();
        ElseClauseSyntax? elseClause = stmt is not EmptyStatementSyntax && Base.PeekKind() == TokenKind.ElseKeyword
            ? new ElseClauseSyntax(Base.Consume(), ParseStatement())
            : null;
        return new ActionBlockSyntax(stmt, elseClause);
    }

    public StatementSyntax ParseAssertionStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var keyword = Base.Consume();
        var next = Base.PeekKind();

        if (next is TokenKind.PropertyKeyword or TokenKind.SequenceKeyword || keyword.Kind == TokenKind.ExpectKeyword)
        {
            Token propOrSeq = next is TokenKind.PropertyKeyword or TokenKind.SequenceKeyword ? Base.Consume() : Token.Empty;
            var kind = (keyword.Kind, propOrSeq.Kind) switch
            {
                (TokenKind.AssertKeyword, _) => SyntaxKind.AssertPropertyStatement,
                (TokenKind.AssumeKeyword, _) => SyntaxKind.AssumePropertyStatement,
                (TokenKind.CoverKeyword, TokenKind.SequenceKeyword) => SyntaxKind.CoverSequenceStatement,
                (TokenKind.CoverKeyword, _) => SyntaxKind.CoverPropertyStatement,
                (TokenKind.RestrictKeyword, _) => SyntaxKind.RestrictPropertyStatement,
                _ => SyntaxKind.ExpectPropertyStatement,
            };
            return new ConcurrentAssertionStatementSyntax(
                kind, label, attributes, keyword, propOrSeq,
                Base.Expect(TokenKind.OpenParenthesis), ParsePropertySpec(), Base.Expect(TokenKind.CloseParenthesis),
                ParseActionBlock());
        }

        DeferredAssertionSyntax? delay = next switch
        {
            TokenKind.Hash => new DeferredAssertionSyntax(Base.Consume(), Base.Expect(TokenKind.IntegerLiteral), Token.Empty),
            TokenKind.FinalKeyword => new DeferredAssertionSyntax(Token.Empty, Token.Empty, Base.Consume()),
            _ => null,
        };
        var immKind = keyword.Kind switch
        {
            TokenKind.AssertKeyword => SyntaxKind.ImmediateAssertStatement,
            TokenKind.AssumeKeyword => SyntaxKind.ImmediateAssumeStatement,
            _ => SyntaxKind.ImmediateCoverStatement,
        };
        return new ImmediateAssertionStatementSyntax(
            immKind, label, attributes, keyword, delay, ParseParenthesizedExpression(), ParseActionBlock());
    }

    private RandCaseStatementSyntax ParseRandCaseStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.RandCaseKeyword);
        List<RandCaseItemSyntax> items = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndCaseKeyword)
        {
            long before = Base.ConsumedCount;
            items.Add(new RandCaseItemSyntax(ParseExpression(), Base.Expect(TokenKind.Colon), ParseStatement()));
            if (Base.ConsumedCount == before) Base.SkipToken();
        }
        return new RandCaseStatementSyntax(label, attributes, kw, new SyntaxList<RandCaseItemSyntax>(items), Base.Expect(TokenKind.EndCaseKeyword));
    }

    private RandSequenceStatementSyntax ParseRandSequenceStatement(NamedLabelSyntax? label, SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.RandSequenceKeyword);
        var op = Base.Expect(TokenKind.OpenParenthesis);
        var firstProd = Base.ConsumeIfOrEmpty(TokenKind.Identifier);
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        List<ProductionSyntax> productions = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndSequenceKeyword)
        {
            var prodBefore = Base.Peek().Location;
            DataTypeSyntax? dt = Base.PeekKind() != TokenKind.Identifier || Base.PeekKindAt(1) == TokenKind.Identifier
                ? ParseDataType(allowImplicit: false)
                : null;
            var name = Base.Expect(TokenKind.Identifier);
            FunctionPortListSyntax? portList = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseFunctionPortList() : null;
            var colon = Base.Expect(TokenKind.Colon);
            List<SyntaxElement<RsRuleSyntax>> rules = [];
            while (!Base.IsAtEnd && Base.PeekKind() is not (TokenKind.Semicolon or TokenKind.EndSequenceKeyword))
            {
                RandJoinClauseSyntax? randJoin = null;
                if (Base.PeekKind() == TokenKind.RandKeyword && Base.PeekKindAt(1) == TokenKind.JoinKeyword)
                {
                    var rkw = Base.Consume();
                    var jkw = Base.Consume();
                    ParenthesizedExpressionSyntax? jexpr = null;
                    if (Base.PeekKind() == TokenKind.OpenParenthesis)
                    {
                        var jop = Base.Consume();
                        var inner = ParseExpression();
                        var jcp = Base.Expect(TokenKind.CloseParenthesis);
                        jexpr = new ParenthesizedExpressionSyntax(jop, inner, jcp);
                    }
                    randJoin = new RandJoinClauseSyntax(rkw, jkw, jexpr);
                }
                List<RsProdSyntax> prods = [];
                while (!Base.IsAtEnd && Base.PeekKind() is not (TokenKind.Or or TokenKind.Semicolon or TokenKind.ColonEquals or TokenKind.EndSequenceKeyword))
                {
                    var before = Base.Peek().Location;
                    prods.Add(ParseRsProd());
                    if (Base.Peek().Location == before)
                    {
                        Base.SkipToken();
                        break;
                    }
                }
                RsWeightClauseSyntax? weightClause = null;
                if (Base.PeekKind() == TokenKind.ColonEquals)
                {
                    var ce = Base.Consume();
                    var weight = ParseRsWeight();
                    RsProdSyntax? codeBlock = Base.PeekKind() == TokenKind.OpenBrace ? ParseRsCodeBlock() : null;
                    weightClause = new RsWeightClauseSyntax(ce, weight, codeBlock);
                }
                rules.Add(new RsRuleSyntax(randJoin, new SyntaxList<RsProdSyntax>(prods), weightClause));
                if (Base.ConsumeIf(TokenKind.Or) is Token bar) rules.Add(bar);
                else break;
            }
            var semi = Base.Expect(TokenKind.Semicolon);
            productions.Add(new ProductionSyntax(dt, name, portList, colon, new SeparatedSyntaxList<RsRuleSyntax>(rules), semi));
            if (Base.Peek().Location == prodBefore) Base.SkipToken();
        }
        return new RandSequenceStatementSyntax(
            label, attributes, kw, op, firstProd, cp,
            new SyntaxList<ProductionSyntax>(productions), Base.Expect(TokenKind.EndSequenceKeyword));
    }

    private RsProdItemSyntax ParseRsProdItem()
    {
        var name = Base.Expect(TokenKind.Identifier);
        ArgumentListSyntax? args = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseArgumentList() : null;
        return new RsProdItemSyntax(name, args);
    }

    private ExpressionSyntax ParseRsWeight()
    {
        // IEEE 1800 §A.6.12: rs_weight_specification ::= integral_number | ps_identifier | ( expression )
        // Must NOT consume `|` (bitwise OR), which separates rs_rules!
        return ParseSubExpression(default, 8);
    }

    private RsProdSyntax ParseRsProd()
    {
        switch (Base.PeekKind())
        {
            case TokenKind.OpenBrace:
                return ParseRsCodeBlock();
            case TokenKind.IfKeyword:
            {
                var ikw = Base.Consume();
                var op = Base.Expect(TokenKind.OpenParenthesis);
                var cond = ParseExpression();
                var cp = Base.Expect(TokenKind.CloseParenthesis);
                var ifItem = ParseRsProdItem();
                RsElseClauseSyntax? els = Base.PeekKind() == TokenKind.ElseKeyword
                    ? new RsElseClauseSyntax(Base.Consume(), ParseRsProdItem())
                    : null;
                return new RsIfElseSyntax(ikw, op, cond, cp, ifItem, els);
            }
            case TokenKind.RepeatKeyword:
            {
                var rkw = Base.Consume();
                var op = Base.Expect(TokenKind.OpenParenthesis);
                var expr = ParseExpression();
                var cp = Base.Expect(TokenKind.CloseParenthesis);
                return new RsRepeatSyntax(rkw, op, expr, cp, ParseRsProdItem());
            }
            case TokenKind.CaseKeyword:
            {
                var ckw = Base.Consume();
                var op = Base.Expect(TokenKind.OpenParenthesis);
                var expr = ParseExpression();
                var cp = Base.Expect(TokenKind.CloseParenthesis);
                List<RsCaseItemSyntax> items = [];
                while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndCaseKeyword)
                {
                    var before = Base.Peek().Location;
                    if (Base.PeekKind() == TokenKind.DefaultKeyword)
                    {
                        var dkw = Base.Consume();
                        var col = Base.ConsumeIfOrEmpty(TokenKind.Colon);
                        var item = ParseRsProdItem();
                        var semi = Base.Expect(TokenKind.Semicolon);
                        items.Add(new DefaultRsCaseItemSyntax(dkw, col, item, semi));
                    }
                    else
                    {
                        var exprs = ParseExpressionList(TokenKind.Colon);
                        var col = Base.Expect(TokenKind.Colon);
                        var item = ParseRsProdItem();
                        var semi = Base.Expect(TokenKind.Semicolon);
                        items.Add(new StandardRsCaseItemSyntax(exprs, col, item, semi));
                    }
                    if (Base.Peek().Location == before) Base.SkipToken();
                }
                var endcase = Base.Expect(TokenKind.EndCaseKeyword);
                return new RsCaseSyntax(ckw, op, expr, cp, new SyntaxList<RsCaseItemSyntax>(items), endcase);
            }
            default:
                return ParseRsProdItem();
        }
    }

    private RsCodeBlockSyntax ParseRsCodeBlock() =>
        new(Base.Expect(TokenKind.OpenBrace), ParseBlockItems(static k => k == TokenKind.CloseBrace), Base.Expect(TokenKind.CloseBrace));

    public ExpressionSyntax ParseExpressionNoLte() =>
        ParseSubExpression(new ExprOptions(DisallowLessThanEquals: true), 0);
}
