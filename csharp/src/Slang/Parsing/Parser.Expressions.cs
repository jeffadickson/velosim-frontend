using Slang.Diagnostics;
using Slang.Syntax;

namespace Slang.Parsing;

public sealed partial class Parser
{
    public ExpressionSyntax ParseExpression() => ParseSubExpression(default, 0);
    public ExpressionSyntax ParseExpressionOrAssignment() => ParseSubExpression(new ExprOptions(AllowAssignment: true), 0);
    public ExpressionSyntax ParseMinTypMaxExpression() => ParseSubExpression(new ExprOptions(AllowMinTypMax: true), 0);

    public ExpressionSyntax ParseSubExpression(ExprOptions opts, int minPrec)
    {
        if (!Base.EnterRecursion())
            return new LiteralExpressionSyntax(SyntaxKind.IntegerLiteralExpression, Token.Missing(TokenKind.IntegerLiteral, Base.Peek().Location));

        var left = ParsePrefixExpression(opts);

        while (true)
        {
            var kind = Base.PeekKind();

            if (opts.AllowMinTypMax && minPrec == 0 && kind == TokenKind.Colon)
            {
                var c1 = Base.Consume();
                var innerOpts = opts with { AllowMinTypMax = false };
                var typ = ParseSubExpression(innerOpts, 0);
                var c2 = Base.Expect(TokenKind.Colon);
                var max = ParseSubExpression(innerOpts, 0);
                left = new MinTypMaxExpressionSyntax(left, c1, typ, c2, max);
                break;
            }

            if (minPrec <= 3 && kind is TokenKind.Question or TokenKind.MatchesKeyword or TokenKind.TripleAnd)
            {
                var condPred = ParseConditionalPredicateRest(left);
                if (Base.PeekKind() == TokenKind.Question)
                {
                    var q = Base.Consume();
                    var attrs = ParseAttributes();
                    var trueExpr = ParseSubExpression(opts with { AllowMinTypMax = false }, 0);
                    var colon = Base.Expect(TokenKind.Colon);
                    var falseExpr = ParseSubExpression(opts, 3);
                    left = new ConditionalExpressionSyntax(condPred, q, attrs, trueExpr, colon, falseExpr);
                    continue;
                }
                left = condPred.Conditions.Elements.Length > 0 && condPred.Conditions.Elements[0] is ConditionalPatternSyntax cp
                    ? cp.Expr
                    : new BadExpressionSyntax(left);
                break;
            }

            if (kind == TokenKind.InsideKeyword)
            {
                int p = SyntaxFacts.GetPrecedence(SyntaxKind.InsideExpression);
                if (p < minPrec) break;
                var inside = Base.Consume();
                left = new InsideExpressionSyntax(left, inside, ParseRangeList());
                continue;
            }

            if (kind == TokenKind.DistKeyword)
            {
                int p = SyntaxFacts.GetPrecedence(SyntaxKind.ExpressionOrDist);
                if (p < minPrec) break;
                left = new ExpressionOrDistSyntax(left, ParseDistConstraintList());
                continue;
            }

            // Do not treat `*)` (attribute close) as a binary multiply operator
            if (kind == TokenKind.Star && Base.PeekKindAt(1) == TokenKind.CloseParenthesis)
                break;

            var opKind = kind == TokenKind.LessThanEquals && opts.AllowAssignment && minPrec <= 1 && !opts.DisallowLessThanEquals
                ? SyntaxKind.NonblockingAssignmentExpression
                : SyntaxFacts.GetBinaryExpression(kind);

            if (opKind == SyntaxKind.Unknown) break;
            if (SyntaxFacts.IsAssignmentOperator(opKind) && !opts.AllowAssignment) break;

            int prec = SyntaxFacts.GetPrecedence(opKind);
            if (prec == 0 || prec < minPrec) break;

            var opTok = Base.Consume();
            var opAttrs = ParseAttributes();

            ExpressionSyntax right;
            if (SyntaxFacts.IsAssignmentOperator(opKind) && SyntaxFacts.IsPossibleDelayOrEventControl(Base.PeekKind()))
            {
                var timing = ParseTimingControl();
                var rhs = ParseSubExpression(opts with { AllowAssignment = false }, 0);
                right = new TimingControlExpressionSyntax(timing, rhs);
            }
            else
            {
                int nextPrec = SyntaxFacts.IsRightAssociative(opKind) || SyntaxFacts.IsAssignmentOperator(opKind) ? prec : prec + 1;
                var rhsOpts = SyntaxFacts.IsAssignmentOperator(opKind) ? opts with { AllowAssignment = false } : opts;
                right = ParseSubExpression(rhsOpts, nextPrec);
            }

            left = new BinaryExpressionSyntax(opKind, left, opTok, opAttrs, right);
        }

        Base.LeaveRecursion();
        return left;
    }

    private ExpressionSyntax ParsePrefixExpression(ExprOptions opts)
    {
        var kind = Base.PeekKind();
        var unaryKind = SyntaxFacts.GetUnaryPrefixExpression(kind);
        if (unaryKind != SyntaxKind.Unknown)
        {
            var opTok = Base.Consume();
            var attrs = ParseAttributes();
            var operand = ParseSubExpression(opts, SyntaxFacts.GetPrecedence(unaryKind));
            return new PrefixUnaryExpressionSyntax(unaryKind, opTok, attrs, operand);
        }

        if (kind == TokenKind.TaggedKeyword)
        {
            var tagged = Base.Consume();
            var member = Base.Expect(TokenKind.Identifier);
            ExpressionSyntax? expr = SyntaxFacts.IsPossibleExpression(Base.PeekKind())
                && Base.PeekKind() is not (TokenKind.Semicolon or TokenKind.Comma or TokenKind.CloseParenthesis or TokenKind.CloseBrace or TokenKind.CloseBracket or TokenKind.Colon)
                ? ParseSubExpression(opts, 15)
                : null;
            return new TaggedUnionExpressionSyntax(tagged, member, expr);
        }

        return ParsePostfixExpression(ParsePrimaryExpression(), opts);
    }

    private ExpressionSyntax ParsePrimaryExpression()
    {
        var kind = Base.PeekKind();

        if (kind == TokenKind.IntegerBase)
            return ParseIntegerVectorLiteral(Token.Empty);

        if (kind == TokenKind.IntegerLiteral)
        {
            if (Base.PeekKindAt(1) == TokenKind.IntegerBase)
                return ParseIntegerVectorLiteral(Base.Consume());
            return new LiteralExpressionSyntax(SyntaxKind.IntegerLiteralExpression, Base.Consume());
        }

        var litKind = SyntaxFacts.GetLiteralExpression(kind);
        if (litKind != SyntaxKind.Unknown)
            return new LiteralExpressionSyntax(litKind, Base.Consume());

        switch (kind)
        {
            case TokenKind.OpenParenthesis:
                return new ParenthesizedExpressionSyntax(
                    Base.Consume(),
                    ParseSubExpression(new ExprOptions(AllowAssignment: true, AllowMinTypMax: true, DisallowLessThanEquals: true), 0),
                    Base.Expect(TokenKind.CloseParenthesis));

            case TokenKind.OpenBrace:
                return ParseConcatenationOrStreaming();

            case TokenKind.ApostropheOpenBrace:
                return new AssignmentPatternExpressionSyntax(null, ParseAssignmentPattern());

            case TokenKind.SignedKeyword or TokenKind.UnsignedKeyword or TokenKind.ConstKeyword when Base.PeekKindAt(1) == TokenKind.Apostrophe:
                return new SignedCastExpressionSyntax(Base.Consume(), Base.Consume(), ParseParenthesizedExpression());

            case TokenKind.NewKeyword:
                return ParseNewExpression(null);

            case TokenKind.TypeKeyword:
                return ParseTypeReference();

            case TokenKind.DefaultKeyword:
                return new LiteralExpressionSyntax(SyntaxKind.DefaultPatternKeyExpression, Base.Consume());

            case TokenKind.Identifier or TokenKind.SystemIdentifier or TokenKind.UnitSystemName or TokenKind.RootSystemName
                or TokenKind.LocalKeyword or TokenKind.ThisKeyword or TokenKind.SuperKeyword:
                var name = ParseName(NameOptions.ExpectingExpression);
                if (name is ScopedNameSyntax { Right.Kind: SyntaxKind.ConstructorName })
                    return ParseNewExpression(name);
                if (Base.PeekKind() == TokenKind.ApostropheOpenBrace)
                    return new AssignmentPatternExpressionSyntax(new NamedTypeSyntax(name), ParseAssignmentPattern());
                return name;

            default:
                if (SyntaxFacts.GetIntegerType(kind) != SyntaxKind.Unknown
                    || SyntaxFacts.GetKeywordType(kind) != SyntaxKind.Unknown
                    || kind is TokenKind.StructKeyword or TokenKind.UnionKeyword or TokenKind.EnumKeyword)
                {
                    var dt = ParseDataType(allowImplicit: false);
                    if (Base.PeekKind() == TokenKind.ApostropheOpenBrace)
                        return new AssignmentPatternExpressionSyntax(dt, ParseAssignmentPattern());
                    return dt;
                }
                var loc = Base.Peek().Location;
                Base.AddDiag(DiagCode.ExpectedExpression, loc);
                return new LiteralExpressionSyntax(SyntaxKind.IntegerLiteralExpression, Token.Missing(TokenKind.IntegerLiteral, loc));
        }
    }

    private ExpressionSyntax ParsePostfixExpression(ExpressionSyntax expr, ExprOptions opts)
    {
        while (true)
        {
            switch (Base.PeekKind())
            {
                case TokenKind.OpenBracket:
                    if (opts.InSequence && Base.PeekKindAt(1) is TokenKind.Star or TokenKind.MinusArrow or TokenKind.Equals)
                        return expr;
                    expr = new ElementSelectExpressionSyntax(expr, ParseElementSelect());
                    break;

                case TokenKind.Dot:
                    var dot = Base.Consume();
                    if (Base.PeekKind() == TokenKind.NewKeyword && expr is NameSyntax nameExpr)
                    {
                        var scoped = new ScopedNameSyntax(nameExpr, dot, new KeywordNameSyntax(SyntaxKind.ConstructorName, Base.Consume()));
                        return ParseNewExpression(scoped);
                    }
                    var memberName = SyntaxFacts.GetKeywordNameExpression(Base.PeekKind()) != SyntaxKind.Unknown
                        ? Base.Consume()
                        : Base.Expect(TokenKind.Identifier);
                    expr = new MemberAccessExpressionSyntax(expr, dot, memberName);
                    break;

                case TokenKind.OpenParenthesis:
                    if (Base.PeekKindAt(1) == TokenKind.Star)
                    {
                        var attrs = ParseAttributes();
                        var args = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseArgumentList() : null;
                        expr = new InvocationExpressionSyntax(expr, attrs, args);
                    }
                    else
                    {
                        expr = new InvocationExpressionSyntax(expr, SyntaxList<AttributeInstanceSyntax>.Empty, ParseArgumentList());
                    }
                    break;

                case TokenKind.Apostrophe:
                    expr = new CastExpressionSyntax(expr, Base.Consume(), ParseParenthesizedExpression());
                    break;

                case TokenKind.WithKeyword when Base.PeekKindAt(1) is TokenKind.OpenParenthesis or TokenKind.OpenBrace:
                    var withKw = Base.Consume();
                    ParenExpressionListSyntax? parenArgs = null;
                    if (Base.PeekKind() == TokenKind.OpenParenthesis)
                        parenArgs = new ParenExpressionListSyntax(Base.Consume(), ParseExpressionList(TokenKind.CloseParenthesis), Base.Expect(TokenKind.CloseParenthesis));
                    var constraints = Base.PeekKind() == TokenKind.OpenBrace ? ParseConstraintBlock() : null;
                    expr = new ArrayOrRandomizeMethodExpressionSyntax(expr, withKw, parenArgs, constraints);
                    break;

                case TokenKind.DoublePlus or TokenKind.DoubleMinus:
                    var postKind = SyntaxFacts.GetUnaryPostfixExpression(Base.PeekKind());
                    expr = new PostfixUnaryExpressionSyntax(postKind, expr, SyntaxList<AttributeInstanceSyntax>.Empty, Base.Consume());
                    break;

                default:
                    return expr;
            }
        }
    }

    private IntegerVectorExpressionSyntax ParseIntegerVectorLiteral(Token size)
    {
        var baseTok = Base.Expect(TokenKind.IntegerBase);
        List<Token> digitToks = [];

        while (SyntaxFacts.IsPossibleVectorDigit(Base.PeekKind()))
        {
            var tok = Base.Consume();
            if (baseTok.NumericFlags.Base == LiteralBase.Hex && tok.Kind == TokenKind.RealLiteral)
            {
                int split = tok.RawText.IndexOfAny(['+', '-']);
                if (split >= 0)
                {
                    digitToks.Add(new Token(TokenKind.Identifier, tok.RawText[..split], tok.Location, tok.TriviaList));
                    Base.SplitAndPushTrailing(tok, split);
                    break;
                }
            }
            digitToks.Add(tok);
            if (Base.Peek().TriviaList.Length > 0) break;
        }

        Token value;
        if (digitToks.Count == 0)
        {
            var loc = baseTok.Range.End;
            Base.AddDiag(DiagCode.ExpectedVectorDigits, loc);
            value = Token.Missing(TokenKind.IntegerLiteral, loc);
        }
        else
        {
            var np = new NumberParser(Base.Diagnostics);
            np.StartVector(baseTok, size.IsEmpty ? null : size);
            for (int i = 0; i < digitToks.Count; i++)
                np.Append(digitToks[i], i == 0);
            value = np.FinishValue(digitToks[0], digitToks.Count == 1);
        }

        return new IntegerVectorExpressionSyntax(size, baseTok, value);
    }

    private PrimaryExpressionSyntax ParseConcatenationOrStreaming()
    {
        var ob = Base.Expect(TokenKind.OpenBrace);
        if (Base.PeekKind() == TokenKind.CloseBrace)
            return new EmptyQueueExpressionSyntax(ob, Base.Consume());

        if (Base.PeekKind() is TokenKind.LeftShift or TokenKind.RightShift)
        {
            var opTok = Base.Consume();
            ExpressionSyntax? sliceSize = null;
            if (Base.PeekKind() != TokenKind.OpenBrace)
            {
                var k = Base.PeekKind();
                sliceSize = SyntaxFacts.GetIntegerType(k) != SyntaxKind.Unknown || SyntaxFacts.GetKeywordType(k) != SyntaxKind.Unknown
                    ? ParseDataType(allowImplicit: false)
                    : ParseExpression();
            }
            var innerOb = Base.Expect(TokenKind.OpenBrace);
            List<SyntaxElement<StreamExpressionSyntax>> exprs = [];
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseBrace)
            {
                var e = ParseExpression();
                var withRange = Base.PeekKind() == TokenKind.WithKeyword
                    ? new StreamExpressionWithRangeSyntax(Base.Consume(), ParseElementSelect())
                    : null;
                exprs.Add(new StreamExpressionSyntax(e, withRange));
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) exprs.Add(comma);
                else break;
            }
            var innerCb = Base.Expect(TokenKind.CloseBrace);
            var cb = Base.Expect(TokenKind.CloseBrace);
            return new StreamingConcatenationExpressionSyntax(ob, opTok, sliceSize, innerOb, new SeparatedSyntaxList<StreamExpressionSyntax>(exprs), innerCb, cb);
        }

        var first = ParseExpression();
        if (Base.PeekKind() == TokenKind.OpenBrace)
        {
            var concat = new ConcatenationExpressionSyntax(Base.Consume(), ParseExpressionList(TokenKind.CloseBrace), Base.Expect(TokenKind.CloseBrace));
            return new MultipleConcatenationExpressionSyntax(ob, first, concat, Base.Expect(TokenKind.CloseBrace));
        }

        List<SyntaxElement<ExpressionSyntax>> list = [first];
        while (Base.ConsumeIf(TokenKind.Comma) is Token comma)
        {
            list.Add(comma);
            if (Base.PeekKind() == TokenKind.CloseBrace) break;
            list.Add(ParseExpression());
        }
        return new ConcatenationExpressionSyntax(ob, new SeparatedSyntaxList<ExpressionSyntax>(list), Base.Expect(TokenKind.CloseBrace));
    }

    public AssignmentPatternSyntax ParseAssignmentPattern()
    {
        var ob = Base.Expect(TokenKind.ApostropheOpenBrace);
        if (Base.PeekKind() == TokenKind.CloseBrace)
            return new SimpleAssignmentPatternSyntax(ob, SeparatedSyntaxList<ExpressionSyntax>.Empty, Base.Consume());

        var first = ParseExpression();

        if (Base.PeekKind() == TokenKind.OpenBrace)
        {
            var iob = Base.Consume();
            var items = ParseExpressionList(TokenKind.CloseBrace);
            var icb = Base.Expect(TokenKind.CloseBrace);
            var cb = Base.Expect(TokenKind.CloseBrace);
            return new ReplicatedAssignmentPatternSyntax(ob, first, iob, items, icb, cb);
        }

        if (Base.PeekKind() == TokenKind.Colon)
        {
            List<SyntaxElement<AssignmentPatternItemSyntax>> items = [new AssignmentPatternItemSyntax(first, Base.Consume(), ParseExpression())];
            while (Base.ConsumeIf(TokenKind.Comma) is Token comma)
            {
                items.Add(comma);
                if (Base.PeekKind() == TokenKind.CloseBrace) break;
                items.Add(new AssignmentPatternItemSyntax(ParseExpression(), Base.Expect(TokenKind.Colon), ParseExpression()));
            }
            return new StructuredAssignmentPatternSyntax(ob, new SeparatedSyntaxList<AssignmentPatternItemSyntax>(items), Base.Expect(TokenKind.CloseBrace));
        }

        List<SyntaxElement<ExpressionSyntax>> simple = [first];
        while (Base.ConsumeIf(TokenKind.Comma) is Token comma)
        {
            simple.Add(comma);
            if (Base.PeekKind() == TokenKind.CloseBrace) break;
            simple.Add(ParseExpression());
        }
        return new SimpleAssignmentPatternSyntax(ob, new SeparatedSyntaxList<ExpressionSyntax>(simple), Base.Expect(TokenKind.CloseBrace));
    }

    private ExpressionSyntax ParseNewExpression(NameSyntax? scoped)
    {
        var newName = scoped ?? new KeywordNameSyntax(SyntaxKind.ConstructorName, Base.Expect(TokenKind.NewKeyword));
        switch (Base.PeekKind())
        {
            case TokenKind.OpenBracket:
                var ob = Base.Consume();
                var sz = ParseExpression();
                var cb = Base.Expect(TokenKind.CloseBracket);
                var init = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseParenthesizedExpression() : null;
                return new NewArrayExpressionSyntax(newName, ob, sz, cb, init);

            case TokenKind.OpenParenthesis:
                if (Base.PeekKindAt(1) == TokenKind.DefaultKeyword && Base.PeekKindAt(2) == TokenKind.CloseParenthesis)
                    return new SuperNewDefaultedArgsExpressionSyntax(newName, Base.Consume(), Base.Consume(), Base.Consume());
                return new NewClassExpressionSyntax(newName, ParseArgumentList());

            default:
                var k = Base.PeekKind();
                if (SyntaxFacts.IsPossibleExpression(k)
                    && k is not (TokenKind.Semicolon or TokenKind.Comma or TokenKind.CloseParenthesis or TokenKind.CloseBrace or TokenKind.CloseBracket or TokenKind.Colon))
                    return new CopyClassExpressionSyntax(newName, ParseExpression());
                return new NewClassExpressionSyntax(newName, null);
        }
    }

    public ParenthesizedExpressionSyntax ParseParenthesizedExpression() =>
        new(Base.Expect(TokenKind.OpenParenthesis), ParseExpression(), Base.Expect(TokenKind.CloseParenthesis));

    public ArgumentListSyntax ParseArgumentList()
    {
        var op = Base.Expect(TokenKind.OpenParenthesis);
        List<SyntaxElement<ArgumentSyntax>> args = [];
        if (Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
            {
                if (Base.PeekKind() == TokenKind.Comma)
                {
                    args.Add(new EmptyArgumentSyntax(Token.Empty));
                    args.Add(Base.Consume());
                    if (Base.PeekKind() == TokenKind.CloseParenthesis)
                    {
                        args.Add(new EmptyArgumentSyntax(Token.Empty));
                        break;
                    }
                    continue;
                }
                if (Base.PeekKind() == TokenKind.Dot)
                {
                    var dot = Base.Consume();
                    var name = Base.Expect(TokenKind.Identifier);
                    var aop = Base.Expect(TokenKind.OpenParenthesis);
                    PropertyExprSyntax? e = Base.PeekKind() == TokenKind.CloseParenthesis ? null : ParsePropertyExpr();
                    var acp = Base.Expect(TokenKind.CloseParenthesis);
                    args.Add(new NamedArgumentSyntax(dot, name, aop, e, acp));
                }
                else
                {
                    args.Add(new OrderedArgumentSyntax(ParsePropertyExpr()));
                }
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma)
                {
                    args.Add(comma);
                    if (Base.PeekKind() == TokenKind.CloseParenthesis)
                    {
                        args.Add(new EmptyArgumentSyntax(Token.Empty));
                        break;
                    }
                }
                else break;
            }
        }
        return new ArgumentListSyntax(op, new SeparatedSyntaxList<ArgumentSyntax>(args), Base.Expect(TokenKind.CloseParenthesis));
    }

    public SeparatedSyntaxList<ExpressionSyntax> ParseExpressionList(TokenKind endKind)
    {
        List<SyntaxElement<ExpressionSyntax>> list = [];
        while (!Base.IsAtEnd && Base.PeekKind() != endKind)
        {
            list.Add(ParseExpression());
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) list.Add(comma);
            else break;
        }
        return new SeparatedSyntaxList<ExpressionSyntax>(list);
    }

    // --- Ranges & Dist ---

    public RangeListSyntax ParseRangeList()
    {
        var ob = Base.Expect(TokenKind.OpenBrace);
        List<SyntaxElement<ExpressionSyntax>> ranges = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseBrace)
        {
            ranges.Add(ParseValueRangeElement());
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) ranges.Add(comma);
            else break;
        }
        return new RangeListSyntax(ob, new SeparatedSyntaxList<ExpressionSyntax>(ranges), Base.Expect(TokenKind.CloseBrace));
    }

    public ExpressionSyntax ParseValueRangeElement()
    {
        if (Base.PeekKind() == TokenKind.OpenBracket)
        {
            var ob = Base.Consume();
            var l = ParseExpression();
            var op = Base.PeekKind() is TokenKind.Colon or TokenKind.PlusDivMinus or TokenKind.PlusModMinus
                ? Base.Consume()
                : Base.Expect(TokenKind.Colon);
            var r = ParseExpression();
            return new ValueRangeExpressionSyntax(ob, l, op, r, Base.Expect(TokenKind.CloseBracket));
        }
        return ParseExpression();
    }

    public DistConstraintListSyntax ParseDistConstraintList()
    {
        var dist = Base.Expect(TokenKind.DistKeyword);
        var ob = Base.Expect(TokenKind.OpenBrace);
        List<SyntaxElement<DistItemBaseSyntax>> items = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseBrace)
        {
            if (Base.PeekKind() == TokenKind.DefaultKeyword)
                items.Add(new DefaultDistItemSyntax(Base.Consume(), ParseDistWeight()));
            else
                items.Add(new DistItemSyntax(ParseValueRangeElement(), ParseDistWeight()));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) items.Add(comma);
            else break;
        }
        return new DistConstraintListSyntax(dist, ob, new SeparatedSyntaxList<DistItemBaseSyntax>(items), Base.Expect(TokenKind.CloseBrace));
    }

    private DistWeightSyntax? ParseDistWeight() =>
        Base.PeekKind() is TokenKind.ColonEquals or TokenKind.ColonSlash
            ? new DistWeightSyntax(Base.Consume(), Token.Empty, ParseExpression())
            : null;

    // --- Conditional Predicates & Patterns ---

    public ConditionalPredicateSyntax ParseConditionalPredicate() =>
        ParseConditionalPredicateRest(ParseSubExpression(default, 4));

    private ConditionalPredicateSyntax ParseConditionalPredicateRest(ExpressionSyntax first)
    {
        List<SyntaxElement<ConditionalPatternSyntax>> conds = [new ConditionalPatternSyntax(first, ParseMatchesClause())];
        while (Base.ConsumeIf(TokenKind.TripleAnd) is Token amp)
        {
            conds.Add(amp);
            conds.Add(new ConditionalPatternSyntax(ParseSubExpression(default, 4), ParseMatchesClause()));
        }
        return new ConditionalPredicateSyntax(new SeparatedSyntaxList<ConditionalPatternSyntax>(conds));
    }

    public MatchesClauseSyntax? ParseMatchesClause() =>
        Base.PeekKind() == TokenKind.MatchesKeyword
            ? new MatchesClauseSyntax(Base.Consume(), ParsePattern())
            : null;

    public PatternSyntax ParsePattern() => Base.PeekKind() switch
    {
        TokenKind.Dot => Base.PeekKindAt(1) == TokenKind.Star
            ? new WildcardPatternSyntax(Base.Consume(), Base.Consume())
            : new VariablePatternSyntax(Base.Consume(), Base.Expect(TokenKind.Identifier)),
        TokenKind.TaggedKeyword => new TaggedPatternSyntax(
            Base.Consume(),
            Base.Expect(TokenKind.Identifier),
            SyntaxFacts.IsPossiblePattern(Base.PeekKind())
            && Base.PeekKind() is not (TokenKind.Colon or TokenKind.Comma or TokenKind.CloseParenthesis or TokenKind.CloseBrace or TokenKind.Question or TokenKind.TripleAnd)
                ? ParsePattern()
                : null),
        TokenKind.ApostropheOpenBrace => ParseStructurePattern(),
        TokenKind.OpenParenthesis => new ParenthesizedPatternSyntax(Base.Consume(), ParsePattern(), Base.Expect(TokenKind.CloseParenthesis)),
        _ => new ExpressionPatternSyntax(ParseSubExpression(default, 4)),
    };

    private StructurePatternSyntax ParseStructurePattern()
    {
        var ob = Base.Consume();
        List<SyntaxElement<StructurePatternMemberSyntax>> members = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseBrace)
        {
            if (Base.PeekKind() == TokenKind.Identifier && Base.PeekKindAt(1) == TokenKind.Colon)
                members.Add(new NamedStructurePatternMemberSyntax(Base.Consume(), Base.Consume(), ParsePattern()));
            else
                members.Add(new OrderedStructurePatternMemberSyntax(ParsePattern()));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) members.Add(comma);
            else break;
        }
        return new StructurePatternSyntax(ob, new SeparatedSyntaxList<StructurePatternMemberSyntax>(members), Base.Expect(TokenKind.CloseBrace));
    }

    // --- Timing Controls & Events ---

    public TimingControlSyntax ParseTimingControl() => Base.PeekKind() switch
    {
        TokenKind.Hash => Base.PeekKindAt(1) == TokenKind.OneStep
            ? new OneStepDelaySyntax(Base.Consume(), Base.Consume())
            : new DelaySyntax(SyntaxKind.DelayControl, Base.Consume(), ParseDelayValue()),
        TokenKind.DoubleHash => new DelaySyntax(SyntaxKind.CycleDelay, Base.Consume(), ParseDelayValue()),
        TokenKind.At => ParseEventControl(),
        TokenKind.RepeatKeyword => new RepeatedEventControlSyntax(
            Base.Consume(),
            Base.Expect(TokenKind.OpenParenthesis),
            ParseExpression(),
            Base.Expect(TokenKind.CloseParenthesis),
            Base.PeekKind() == TokenKind.At ? ParseEventControl() : null),
        _ => new DelaySyntax(
            SyntaxKind.DelayControl,
            Token.Missing(TokenKind.Hash, Base.Peek().Location),
            new LiteralExpressionSyntax(SyntaxKind.IntegerLiteralExpression, Token.Missing(TokenKind.IntegerLiteral, Base.Peek().Location))),
    };

    public TimingControlSyntax ParseEventControl()
    {
        var at = Base.Expect(TokenKind.At);
        if (Base.PeekKind() == TokenKind.Star)
            return new ImplicitEventControlSyntax(at, Token.Empty, Base.Consume(), Token.Empty);
        if (Base.PeekKind() == TokenKind.OpenParenthesis)
        {
            if (Base.PeekKindAt(1) == TokenKind.Star && Base.PeekKindAt(2) == TokenKind.CloseParenthesis)
                return new ImplicitEventControlSyntax(at, Base.Consume(), Base.Consume(), Base.Consume());
            var op = Base.Consume();
            var inner = ParseEventExpression();
            var cp = Base.Expect(TokenKind.CloseParenthesis);
            return new EventControlWithExpressionSyntax(at, new ParenthesizedEventExpressionSyntax(op, inner, cp));
        }
        return new EventControlSyntax(at, ParseName());
    }

    public EventExpressionSyntax ParseEventExpression()
    {
        var left = ParsePrimaryEventExpression();
        while (Base.PeekKind() is TokenKind.OrKeyword or TokenKind.Comma)
            left = new BinaryEventExpressionSyntax(left, Base.Consume(), ParsePrimaryEventExpression());
        return left;
    }

    private EventExpressionSyntax ParsePrimaryEventExpression()
    {
        if (Base.PeekKind() == TokenKind.OpenParenthesis)
            return new ParenthesizedEventExpressionSyntax(Base.Consume(), ParseEventExpression(), Base.Expect(TokenKind.CloseParenthesis));

        var edge = Base.PeekKind() is TokenKind.PosEdgeKeyword or TokenKind.NegEdgeKeyword or TokenKind.EdgeKeyword
            ? Base.Consume()
            : Token.Empty;
        var expr = ParseExpression();
        var iff = Base.PeekKind() == TokenKind.IffKeyword
            ? new IffEventClauseSyntax(Base.Consume(), ParseExpression())
            : null;
        return new SignalEventExpressionSyntax(edge, expr, iff);
    }

    // --- SVA Sequence & Property Expressions ---

    public PropertySpecSyntax ParsePropertySpec()
    {
        TimingControlSyntax? clocking = Base.PeekKind() == TokenKind.At ? ParseEventControl() : null;
        DisableIffSyntax? disable = Base.PeekKind() == TokenKind.DisableKeyword && Base.PeekKindAt(1) == TokenKind.IffKeyword
            ? new DisableIffSyntax(Base.Consume(), Base.Consume(), Base.Expect(TokenKind.OpenParenthesis), ParseExpression(), Base.Expect(TokenKind.CloseParenthesis))
            : null;
        return new PropertySpecSyntax(clocking, disable, ParsePropertyExpr());
    }

    public PropertyExprSyntax ParsePropertyExpr() => ParsePropertySubExpr(0);

    private PropertyExprSyntax ParsePropertySubExpr(int minPrec)
    {
        if (!Base.EnterRecursion())
            return new SimplePropertyExprSyntax(ParseSequenceExpr());

        var left = ParsePropertyPrefix();
        while (true)
        {
            var binKind = SyntaxFacts.GetBinaryPropertyExpr(Base.PeekKind());
            if (binKind == SyntaxKind.Unknown) break;
            int prec = SyntaxFacts.GetPrecedence(binKind);
            if (prec == 0 || prec < minPrec) break;
            var op = Base.Consume();
            int nextPrec = SyntaxFacts.IsRightAssociative(binKind) ? prec : prec + 1;
            left = new BinaryPropertyExprSyntax(binKind, left, op, ParsePropertySubExpr(nextPrec));
        }
        Base.LeaveRecursion();
        return left;
    }

    private PropertyExprSyntax ParsePropertyPrefix()
    {
        switch (Base.PeekKind())
        {
            case TokenKind.At:
                return new ClockingPropertyExprSyntax(ParseEventControl(), ParsePropertyExpr());
            case TokenKind.StrongKeyword or TokenKind.WeakKeyword:
                return new StrongWeakPropertyExprSyntax(Base.Consume(), Base.Expect(TokenKind.OpenParenthesis), ParseSequenceExpr(), Base.Expect(TokenKind.CloseParenthesis));
            case TokenKind.NotKeyword:
                return new UnaryPropertyExprSyntax(Base.Consume(), ParsePropertyExpr());
            case TokenKind.NextTimeKeyword or TokenKind.SNextTimeKeyword or TokenKind.AlwaysKeyword or TokenKind.SAlwaysKeyword or TokenKind.EventuallyKeyword or TokenKind.SEventuallyKeyword:
                var op = Base.Consume();
                if (Base.PeekKind() == TokenKind.OpenBracket)
                {
                    var ob = Base.Consume();
                    SelectorSyntax? sel = Base.PeekKind() == TokenKind.CloseBracket ? null : ParseSelector();
                    return new UnarySelectPropertyExprSyntax(op, ob, sel, Base.Expect(TokenKind.CloseBracket), ParsePropertyExpr());
                }
                return new UnaryPropertyExprSyntax(op, ParsePropertyExpr());
            case TokenKind.AcceptOnKeyword or TokenKind.RejectOnKeyword or TokenKind.SyncAcceptOnKeyword or TokenKind.SyncRejectOnKeyword:
                return new AcceptOnPropertyExprSyntax(Base.Consume(), Base.Expect(TokenKind.OpenParenthesis), ParseExpression(), Base.Expect(TokenKind.CloseParenthesis), ParsePropertyExpr());
            case TokenKind.IfKeyword:
                var ifKw = Base.Consume();
                var opP = Base.Expect(TokenKind.OpenParenthesis);
                var cond = ParseExpression();
                var cpP = Base.Expect(TokenKind.CloseParenthesis);
                var body = ParsePropertyExpr();
                var els = Base.PeekKind() == TokenKind.ElseKeyword ? new ElsePropertyClauseSyntax(Base.Consume(), ParsePropertyExpr()) : null;
                return new ConditionalPropertyExprSyntax(ifKw, opP, cond, cpP, body, els);
            case TokenKind.CaseKeyword:
                var cKw = Base.Consume();
                var cop = Base.Expect(TokenKind.OpenParenthesis);
                var cExpr = ParseExpression();
                var ccp = Base.Expect(TokenKind.CloseParenthesis);
                List<PropertyCaseItemSyntax> items = [];
                while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndCaseKeyword)
                {
                    if (Base.PeekKind() == TokenKind.DefaultKeyword)
                        items.Add(new DefaultPropertyCaseItemSyntax(Base.Consume(), Base.ConsumeIfOrEmpty(TokenKind.Colon), ParsePropertyExpr(), Base.ConsumeIfOrEmpty(TokenKind.Semicolon)));
                    else
                        items.Add(new StandardPropertyCaseItemSyntax(ParseExpressionList(TokenKind.Colon), Base.Expect(TokenKind.Colon), ParsePropertyExpr(), Base.Expect(TokenKind.Semicolon)));
                }
                return new CasePropertyExprSyntax(cKw, cop, cExpr, ccp, new SyntaxList<PropertyCaseItemSyntax>(items), Base.Expect(TokenKind.EndCaseKeyword));
            default:
                return new SimplePropertyExprSyntax(ParseSequenceExpr());
        }
    }

    public SequenceExprSyntax ParseSequenceExpr() => ParseSequenceSubExpr(0);

    private SequenceExprSyntax ParseSequenceSubExpr(int minPrec)
    {
        var left = ParseSequenceDelayed();
        while (true)
        {
            var binKind = SyntaxFacts.GetBinarySequenceExpr(Base.PeekKind());
            if (binKind == SyntaxKind.Unknown) break;
            int prec = SyntaxFacts.GetPrecedence(binKind);
            if (prec == 0 || prec < minPrec) break;
            var op = Base.Consume();
            int nextPrec = SyntaxFacts.IsRightAssociative(binKind) ? prec : prec + 1;
            left = new BinarySequenceExprSyntax(binKind, left, op, ParseSequenceSubExpr(nextPrec));
        }
        return left;
    }

    private SequenceExprSyntax ParseSequenceDelayed()
    {
        if (Base.PeekKind() == TokenKind.DoubleHash)
        {
            List<DelayedSequenceElementSyntax> elems = [];
            while (Base.PeekKind() == TokenKind.DoubleHash)
                elems.Add(ParseDelayedSequenceElement());
            return new DelayedSequenceExprSyntax(null, new SyntaxList<DelayedSequenceElementSyntax>(elems));
        }
        var first = ParseSequencePrimary();
        if (Base.PeekKind() == TokenKind.DoubleHash)
        {
            List<DelayedSequenceElementSyntax> elems = [];
            while (Base.PeekKind() == TokenKind.DoubleHash)
                elems.Add(ParseDelayedSequenceElement());
            return new DelayedSequenceExprSyntax(first, new SyntaxList<DelayedSequenceElementSyntax>(elems));
        }
        return first;
    }

    private DelayedSequenceElementSyntax ParseDelayedSequenceElement()
    {
        var dh = Base.Expect(TokenKind.DoubleHash);
        if (Base.PeekKind() == TokenKind.OpenBracket)
        {
            var ob = Base.Consume();
            var op = Base.PeekKind() is TokenKind.Star or TokenKind.Plus ? Base.Consume() : Token.Empty;
            SelectorSyntax? rng = op.IsEmpty && Base.PeekKind() != TokenKind.CloseBracket ? ParseSelector() : null;
            var cb = Base.Expect(TokenKind.CloseBracket);
            return new DelayedSequenceElementSyntax(dh, null, ob, op, rng, cb, ParseSequencePrimary());
        }
        return new DelayedSequenceElementSyntax(dh, ParseDelayValue(), Token.Empty, Token.Empty, null, Token.Empty, ParseSequencePrimary());
    }

    private SequenceExprSyntax ParseSequencePrimary() => Base.PeekKind() switch
    {
        TokenKind.FirstMatchKeyword => new FirstMatchSequenceExprSyntax(
            Base.Consume(),
            Base.Expect(TokenKind.OpenParenthesis),
            ParseSequenceExpr(),
            ParseSequenceMatchList(),
            Base.Expect(TokenKind.CloseParenthesis)),
        TokenKind.At => new ClockingSequenceExprSyntax(ParseEventControl(), ParseSequencePrimary()),
        _ => new SimpleSequenceExprSyntax(ParseSubExpression(new ExprOptions(InSequence: true), 0), ParseSequenceRepetition()),
    };

    private SequenceMatchListSyntax? ParseSequenceMatchList()
    {
        if (Base.PeekKind() != TokenKind.Comma) return null;
        var comma = Base.Consume();
        List<SyntaxElement<PropertyExprSyntax>> items = [];
        while (true)
        {
            items.Add(new SimplePropertyExprSyntax(new SimpleSequenceExprSyntax(ParseExpressionOrAssignment(), null)));
            if (Base.ConsumeIf(TokenKind.Comma) is Token c) items.Add(c);
            else break;
        }
        return new SequenceMatchListSyntax(comma, new SeparatedSyntaxList<PropertyExprSyntax>(items));
    }

    private SequenceRepetitionSyntax? ParseSequenceRepetition()
    {
        if (Base.PeekKind() == TokenKind.OpenBracket
            && Base.PeekKindAt(1) is TokenKind.Star or TokenKind.Plus or TokenKind.MinusArrow or TokenKind.Equals)
        {
            var ob = Base.Consume();
            var op = Base.Consume();
            SelectorSyntax? sel = Base.PeekKind() == TokenKind.CloseBracket ? null : ParseSelector();
            return new SequenceRepetitionSyntax(ob, op, sel, Base.Expect(TokenKind.CloseBracket));
        }
        return null;
    }
}
