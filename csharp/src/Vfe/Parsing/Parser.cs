using Vfe.Diagnostics;
using Vfe.Syntax;

namespace Vfe.Parsing;

public sealed class ParserOptions
{
    public int MaxRecursionDepth { get; init; } = 1024;
    /// <summary>Tallest expression tree accepted, counting each operator of a left-associative chain.</summary>
    public int MaxTreeHeight { get; init; } = 8192;
    public LanguageVersion LanguageVersion { get; init; } = LanguageVersion.V1800_2017;
}

public readonly record struct ExprOptions(
    bool AllowAssignment = false,
    bool AllowMinTypMax = false,
    bool InSequence = false,
    bool DisallowLessThanEquals = false,
    bool InConstraint = false);

public enum NameOptions : byte
{
    None,
    ExpectingExpression,
    IsType,
    NoClassScope,
    Foreach,
}

/// <summary>Recursive-descent SystemVerilog parser returning strongly-typed C# 15 closed CST nodes.</summary>
public sealed partial class Parser
{
    public ParserBase Base { get; }
    public ParserOptions Options { get; }
    public ParserMetadata Meta { get; } = new();

    public Parser(Preprocessor preprocessor, ParserOptions? options = null)
    {
        Options = options ?? new ParserOptions();
        Base = new ParserBase(preprocessor, Options.MaxRecursionDepth, Options.MaxTreeHeight);
    }

    public CompilationUnitSyntax ParseCompilationUnit()
    {
        List<MemberSyntax> members = [];
        while (!Base.IsAtEnd)
        {
            if (ParseMember() is MemberSyntax member)
                members.Add(member);
            else
            {
                Base.AddDiag(DiagCode.ExpectedMember, Base.Peek().Location);
                Base.SkipToken();
            }
        }

        var eof = Base.ConsumeEof();
        Meta.EofToken = eof;
        Meta.DefaultNetType = Base.Preprocessor.DefaultNetType;
        Meta.UnconnectedDrive = Base.Preprocessor.UnconnectedDrive;
        Meta.DefaultTimeScale = Base.Preprocessor.DefaultTimeScale;

        return new CompilationUnitSyntax(new SyntaxList<MemberSyntax>(members), eof);
    }

    // --- Attributes ---

    public SyntaxList<AttributeInstanceSyntax> ParseAttributes()
    {
        if (Base.PeekKind() != TokenKind.OpenParenthesis || Base.PeekKindAt(1) != TokenKind.Star)
            return SyntaxList<AttributeInstanceSyntax>.Empty;

        List<AttributeInstanceSyntax> list = [];
        while (Base.PeekKind() == TokenKind.OpenParenthesis && Base.PeekKindAt(1) == TokenKind.Star)
        {
            var openParen = Base.Consume();
            var openStar = Base.Consume();
            List<SyntaxElement<AttributeSpecSyntax>> specs = [];
            while (true)
            {
                var k = Base.PeekKind();
                if (k == TokenKind.EndOfFile || SyntaxFacts.IsEndOfAttribute(k)) break;
                var name = Base.Expect(TokenKind.Identifier);
                var val = Base.PeekKind() == TokenKind.Equals ? ParseEqualsValueClause() : null;
                specs.Add(new AttributeSpecSyntax(name, val));
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) specs.Add(comma);
                else break;
            }
            var closeStar = Base.Expect(TokenKind.Star);
            var closeParen = Base.Expect(TokenKind.CloseParenthesis);
            list.Add(new AttributeInstanceSyntax(openParen, openStar, new SeparatedSyntaxList<AttributeSpecSyntax>(specs), closeStar, closeParen));
        }
        return new SyntaxList<AttributeInstanceSyntax>(list);
    }

    // --- Common Clauses ---

    public EqualsValueClauseSyntax ParseEqualsValueClause(bool allowMinTypMax = false)
    {
        var eq = Base.Expect(TokenKind.Equals);
        var expr = allowMinTypMax ? ParseMinTypMaxExpression() : ParseExpression();
        return new EqualsValueClauseSyntax(eq, expr);
    }

    public NamedBlockClauseSyntax? ParseNamedBlockClause()
    {
        if (Base.PeekKind() != TokenKind.Colon) return null;
        var colon = Base.Consume();
        var name = Base.PeekKind() == TokenKind.NewKeyword
            ? Base.Consume()
            : Base.Expect(TokenKind.Identifier);
        return new NamedBlockClauseSyntax(colon, name);
    }

    public NamedLabelSyntax? ParseNamedLabel()
    {
        if (Base.PeekKind() != TokenKind.Identifier || Base.PeekKindAt(1) != TokenKind.Colon) return null;
        var name = Base.Consume();
        var colon = Base.Consume();
        return new NamedLabelSyntax(name, colon);
    }

    private bool IsIdentKind(TokenKind k, int offset = 0) =>
        k == TokenKind.Identifier || (k == TokenKind.GlobalKeyword && Base.PeekKindAt(offset + 1) != TokenKind.ClockingKeyword);

    private Token ExpectIdent() =>
        IsIdentKind(Base.PeekKind()) ? Base.Consume() : Base.Expect(TokenKind.Identifier);

    public DeclaratorSyntax ParseDeclarator(bool allowMinTypMax = false)
    {
        var name = ExpectIdent();
        var dims = ParseVariableDimensions();
        var init = Base.PeekKind() == TokenKind.Equals ? ParseEqualsValueClause(allowMinTypMax) : null;
        return new DeclaratorSyntax(name, dims, init);
    }

    public SeparatedSyntaxList<DeclaratorSyntax> ParseDeclarators(bool allowMinTypMax = false)
    {
        var first = ParseDeclarator(allowMinTypMax);
        if (Base.PeekKind() != TokenKind.Comma)
            return new SeparatedSyntaxList<DeclaratorSyntax>([first]);
        List<SyntaxElement<DeclaratorSyntax>> list = [with(capacity: 4), first];
        while (Base.ConsumeIf(TokenKind.Comma) is Token comma)
        {
            list.Add(comma);
            list.Add(ParseDeclarator(allowMinTypMax));
        }
        return new SeparatedSyntaxList<DeclaratorSyntax>(list);
    }

    // --- Dimensions & Selectors ---

    public SyntaxList<VariableDimensionSyntax> ParseVariableDimensions()
    {
        if (Base.PeekKind() != TokenKind.OpenBracket) return SyntaxList<VariableDimensionSyntax>.Empty;
        var first = ParseVariableDimension();
        if (Base.PeekKind() != TokenKind.OpenBracket)
            return new SyntaxList<VariableDimensionSyntax>([first]);
        List<VariableDimensionSyntax> dims = [with(capacity: 4), first];
        while (Base.PeekKind() == TokenKind.OpenBracket)
            dims.Add(ParseVariableDimension());
        return new SyntaxList<VariableDimensionSyntax>(dims);
    }

    public VariableDimensionSyntax ParseVariableDimension()
    {
        var ob = Base.Expect(TokenKind.OpenBracket);
        DimensionSpecifierSyntax? spec = Base.PeekKind() == TokenKind.CloseBracket ? null : ParseDimensionSpecifier();
        var cb = Base.Expect(TokenKind.CloseBracket);
        return new VariableDimensionSyntax(ob, spec, cb);
    }

    public DimensionSpecifierSyntax ParseDimensionSpecifier()
    {
        switch (Base.PeekKind())
        {
            case TokenKind.Star:
                return new WildcardDimensionSpecifierSyntax(Base.Consume());
            case TokenKind.Dollar when Base.PeekKindAt(1) is TokenKind.CloseBracket or TokenKind.Colon:
                var dollar = Base.Consume();
                ColonExpressionClauseSyntax? maxSize = null;
                if (Base.PeekKind() == TokenKind.Colon)
                    maxSize = new ColonExpressionClauseSyntax(Base.Consume(), ParseExpression());
                return new QueueDimensionSpecifierSyntax(dollar, maxSize);
            default:
                if (IsAssociativeDimensionType())
                    return new RangeDimensionSpecifierSyntax(new BitSelectSyntax(ParseDataType(allowImplicit: false)));
                return new RangeDimensionSpecifierSyntax(ParseSelector());
        }
    }

    private bool IsAssociativeDimensionType()
    {
        var k = Base.PeekKind();
        // A keyword before an apostrophe starts a cast, as in [int'(N) - 1:0].
        if (k == TokenKind.Identifier || Base.PeekKindAt(1) == TokenKind.Apostrophe) return false;
        return SyntaxFacts.IsPossibleDataType(k) && k is not (TokenKind.OpenBracket or TokenKind.UnitSystemName);
    }

    public ElementSelectSyntax ParseElementSelect()
    {
        var ob = Base.Expect(TokenKind.OpenBracket);
        SelectorSyntax? sel = Base.PeekKind() == TokenKind.CloseBracket ? null : ParseSelector();
        var cb = Base.Expect(TokenKind.CloseBracket);
        return new ElementSelectSyntax(ob, sel, cb);
    }

    public SelectorSyntax ParseSelector()
    {
        var expr = ParseExpression();
        SyntaxKind? rangeKind = Base.PeekKind() switch
        {
            TokenKind.Colon => SyntaxKind.SimpleRangeSelect,
            TokenKind.PlusColon => SyntaxKind.AscendingRangeSelect,
            TokenKind.MinusColon => SyntaxKind.DescendingRangeSelect,
            _ => null,
        };
        if (rangeKind is SyntaxKind rk)
        {
            var range = Base.Consume();
            var right = ParseExpression();
            return new RangeSelectSyntax(rk, expr, range, right);
        }
        return new BitSelectSyntax(expr);
    }

    // --- Names ---

    public NameSyntax ParseName(NameOptions opts = NameOptions.None)
    {
        int outerTree = Base.BeginTree();
        var left = ParseNamePrimary(opts);
        while (true)
        {
            var k = Base.PeekKind();
            if (k == TokenKind.DoubleColon)
            {
                if (opts == NameOptions.NoClassScope) break;
                var sep = Base.Consume();
                var right = ParseNamePrimary(opts);
                left = Base.GrowTree() ? new ScopedNameSyntax(left, sep, right) : right;
            }
            else if (k == TokenKind.Dot && opts is not (NameOptions.IsType or NameOptions.ExpectingExpression))
            {
                var sep = Base.Consume();
                var right = ParseNamePrimary(opts);
                left = Base.GrowTree() ? new ScopedNameSyntax(left, sep, right) : right;
            }
            else break;
        }
        Base.EndTree(outerTree);
        return left;
    }

    public NameSyntax ParseNamePrimary(NameOptions opts)
    {
        var kind = Base.PeekKind();
        var kwKind = SyntaxFacts.GetKeywordNameExpression(kind);
        if (kwKind != SyntaxKind.Unknown)
            return new KeywordNameSyntax(kwKind, Base.Consume());

        if (kind == TokenKind.SystemIdentifier)
            return new SystemNameSyntax(Base.Consume());

        if (IsIdentKind(kind))
        {
            var id = Base.Consume();
            if (Base.PeekKind() == TokenKind.Hash
                && Base.PeekKindAt(1) == TokenKind.OpenParenthesis
                && (opts == NameOptions.IsType || IsClassSpecializationAhead()))
            {
                return new ClassNameSyntax(id, ParseParameterValueAssignment());
            }

            bool CanConsumeSelect()
            {
                if (opts == NameOptions.IsType || Base.PeekKind() != TokenKind.OpenBracket) return false;
                var k1 = Base.PeekKindAt(1);
                if (k1 is TokenKind.Star or TokenKind.MinusArrow or TokenKind.Equals) return false;
                if (k1 == TokenKind.Plus && Base.PeekKindAt(2) == TokenKind.CloseBracket) return false;
                if (opts == NameOptions.Foreach && IsFinalForeachBracket()) return false;
                return true;
            }

            if (CanConsumeSelect())
            {
                var first = ParseElementSelect();
                if (!CanConsumeSelect())
                {
                    return new IdentifierSelectNameSyntax(id, new SyntaxList<ElementSelectSyntax>([first]));
                }
                List<ElementSelectSyntax> sels = [with(capacity: 4), first];
                while (CanConsumeSelect())
                {
                    sels.Add(ParseElementSelect());
                }
                return new IdentifierSelectNameSyntax(id, new SyntaxList<ElementSelectSyntax>(sels));
            }
            return new IdentifierNameSyntax(id);
        }

        return new IdentifierNameSyntax(Base.Expect(TokenKind.Identifier));
    }

    private bool IsClassSpecializationAhead()
    {
        if (Base.PeekKind() != TokenKind.Hash || Base.PeekKindAt(1) != TokenKind.OpenParenthesis)
            return false;
        int? after = ScanBalancedParens(1);
        return after is int idx && Base.PeekKindAt(idx) is TokenKind.DoubleColon
            or TokenKind.CloseParenthesis or TokenKind.Comma
            or TokenKind.Apostrophe or TokenKind.ApostropheOpenBrace
            or TokenKind.Semicolon or TokenKind.Equals or TokenKind.Dot;
    }

    private bool IsFinalForeachBracket()
    {
        if (Base.PeekKind() != TokenKind.OpenBracket) return false;
        int idx = 1, depth = 1;
        while (depth > 0)
        {
            switch (Base.PeekKindAt(idx++))
            {
                case TokenKind.EndOfFile: return false;
                case TokenKind.OpenBracket: depth++; break;
                case TokenKind.CloseBracket: depth--; break;
            }
        }
        return Base.PeekKindAt(idx) == TokenKind.CloseParenthesis;
    }

    public ParameterValueAssignmentSyntax ParseParameterValueAssignment()
    {
        var hash = Base.Expect(TokenKind.Hash);
        var openParen = Base.Expect(TokenKind.OpenParenthesis);
        List<SyntaxElement<ParamAssignmentSyntax>> parameters = [];
        if (Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
            {
                if (Base.PeekKind() == TokenKind.Dot)
                {
                    var dot = Base.Consume();
                    var name = Base.Expect(TokenKind.Identifier);
                    var op = Base.Expect(TokenKind.OpenParenthesis);
                    ExpressionSyntax? expr = Base.PeekKind() == TokenKind.CloseParenthesis ? null : ParseParamValueExpr();
                    var cp = Base.Expect(TokenKind.CloseParenthesis);
                    parameters.Add(new NamedParamAssignmentSyntax(dot, name, op, expr, cp));
                }
                else
                {
                    parameters.Add(new OrderedParamAssignmentSyntax(ParseParamValueExpr()));
                }
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) parameters.Add(comma);
                else break;
            }
        }
        var closeParen = Base.Expect(TokenKind.CloseParenthesis);
        return new ParameterValueAssignmentSyntax(hash, openParen, new SeparatedSyntaxList<ParamAssignmentSyntax>(parameters), closeParen);
    }

    private ExpressionSyntax ParseParamValueExpr() =>
        IsExplicitDataTypeArg()
            ? ParseDataType(allowImplicit: false)
            : ParseSubExpression(new ExprOptions(AllowMinTypMax: true), 0);

    private bool IsExplicitDataTypeArg()
    {
        var k = Base.PeekKind();
        if (SyntaxFacts.GetIntegerType(k) != SyntaxKind.Unknown
            || SyntaxFacts.GetKeywordType(k) != SyntaxKind.Unknown
            || k is TokenKind.StructKeyword or TokenKind.UnionKeyword or TokenKind.EnumKeyword or TokenKind.VirtualKeyword)
        {
            return Base.PeekKindAt(1) != TokenKind.Apostrophe;
        }
        if (k is TokenKind.Identifier or TokenKind.UnitSystemName or TokenKind.LocalKeyword)
        {
            if (ScanQualifiedName(0) is int after && after > 0
                && Base.PeekKindAt(after - 1) == TokenKind.CloseParenthesis)
            {
                var next = Base.PeekKindAt(after);
                if (next is TokenKind.Comma or TokenKind.CloseParenthesis or TokenKind.OpenBracket)
                    return true;
            }
        }
        return false;
    }

    // --- Data Types ---

    public DataTypeSyntax ParseDataType(bool allowImplicit)
    {
        var kind = Base.PeekKind();

        var intKind = SyntaxFacts.GetIntegerType(kind);
        if (intKind != SyntaxKind.Unknown)
        {
            var kw = Base.Consume();
            var signing = ConsumeSigning();
            var dims = ParseVariableDimensions();
            return new IntegerTypeSyntax(intKind, kw, signing, dims);
        }

        var kwType = kind switch
        {
            TokenKind.UntypedKeyword => SyntaxKind.Untyped,
            TokenKind.PropertyKeyword => SyntaxKind.PropertyType,
            TokenKind.SequenceKeyword => SyntaxKind.SequenceType,
            _ => SyntaxFacts.GetKeywordType(kind),
        };
        if (kwType != SyntaxKind.Unknown)
            return new KeywordTypeSyntax(kwType, Base.Consume());

        switch (kind)
        {
            case TokenKind.StructKeyword or TokenKind.UnionKeyword:
                return ParseStructUnionType();
            case TokenKind.EnumKeyword:
                return ParseEnumType();
            case TokenKind.VirtualKeyword:
                return ParseVirtualInterfaceType();
            case TokenKind.TypeKeyword:
                return ParseTypeReference();
            case TokenKind.SignedKeyword or TokenKind.UnsignedKeyword or TokenKind.OpenBracket:
                return new ImplicitTypeSyntax(ConsumeSigning(), ParseVariableDimensions(), Token.Empty);
            case TokenKind.Identifier or TokenKind.UnitSystemName or TokenKind.LocalKeyword:
                return new NamedTypeSyntax(ParseNamedTypeName());
            default:
                if (allowImplicit)
                    return new ImplicitTypeSyntax(Token.Empty, SyntaxList<VariableDimensionSyntax>.Empty, Token.Empty);
                return new NamedTypeSyntax(ParseNamedTypeName());
        }
    }

    private NameSyntax ParseNamedTypeName()
    {
        var name = ParseName(NameOptions.IsType);
        bool CanConsumePackedDim() =>
            Base.PeekKind() == TokenKind.OpenBracket
            && Base.PeekKindAt(1) is not (TokenKind.Star or TokenKind.MinusArrow or TokenKind.Equals);

        if (CanConsumePackedDim())
        {
            if (name is IdentifierNameSyntax id)
            {
                List<ElementSelectSyntax> selectors = [];
                while (CanConsumePackedDim())
                    selectors.Add(ParseElementSelect());
                return new IdentifierSelectNameSyntax(id.Identifier, new SyntaxList<ElementSelectSyntax>(selectors));
            }
            if (name is ScopedNameSyntax { Right: IdentifierNameSyntax rid } sn)
            {
                List<ElementSelectSyntax> selectors = [];
                while (CanConsumePackedDim())
                    selectors.Add(ParseElementSelect());
                var selRight = new IdentifierSelectNameSyntax(rid.Identifier, new SyntaxList<ElementSelectSyntax>(selectors));
                return new ScopedNameSyntax(sn.Left, sn.Separator, selRight);
            }
        }
        return name;
    }

    public Token ConsumeSigning() =>
        Base.PeekKind() is TokenKind.SignedKeyword or TokenKind.UnsignedKeyword ? Base.Consume() : Token.Empty;

    private StructUnionTypeSyntax ParseStructUnionType()
    {
        var kw = Base.Consume();
        var kind = kw.Kind == TokenKind.StructKeyword ? SyntaxKind.StructType : SyntaxKind.UnionType;
        var taggedOrSoft = Base.PeekKind() is TokenKind.TaggedKeyword or TokenKind.SoftKeyword ? Base.Consume() : Token.Empty;
        var packed = Base.ConsumeIfOrEmpty(TokenKind.PackedKeyword);
        var signing = ConsumeSigning();
        var ob = Base.Expect(TokenKind.OpenBrace);
        List<StructUnionMemberSyntax> members = [];
        bool nested = Base.EnterRecursion();
        while (nested && !Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseBrace)
        {
            long before = Base.ConsumedCount;
            var attrs = ParseAttributes();
            var rand = Base.PeekKind() is TokenKind.RandKeyword or TokenKind.RandCKeyword ? Base.Consume() : Token.Empty;
            var dt = ParseDataType(allowImplicit: false);
            var decls = ParseDeclarators();
            var semi = Base.Expect(TokenKind.Semicolon);
            members.Add(new StructUnionMemberSyntax(attrs, rand, dt, decls, semi));
            if (Base.ConsumedCount == before) Base.SkipToken();
        }
        if (nested) Base.LeaveRecursion();
        var cb = Base.Expect(TokenKind.CloseBrace);
        var dims = ParseVariableDimensions();
        return new StructUnionTypeSyntax(kind, kw, taggedOrSoft, packed, signing, ob, new SyntaxList<StructUnionMemberSyntax>(members), cb, dims);
    }

    private EnumTypeSyntax ParseEnumType()
    {
        var kw = Base.Consume();
        DataTypeSyntax? baseType = Base.PeekKind() != TokenKind.OpenBrace ? ParseDataType(allowImplicit: false) : null;
        var ob = Base.Expect(TokenKind.OpenBrace);
        List<SyntaxElement<DeclaratorSyntax>> members = [];
        if (Base.PeekKind() != TokenKind.CloseBrace)
        {
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseBrace)
            {
                members.Add(ParseDeclarator());
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) members.Add(comma);
                else break;
            }
        }
        var cb = Base.Expect(TokenKind.CloseBrace);
        var dims = ParseVariableDimensions();
        return new EnumTypeSyntax(kw, baseType, ob, new SeparatedSyntaxList<DeclaratorSyntax>(members), cb, dims);
    }

    private VirtualInterfaceTypeSyntax ParseVirtualInterfaceType()
    {
        var vkw = Base.Expect(TokenKind.VirtualKeyword);
        var ikw = Base.ConsumeIfOrEmpty(TokenKind.InterfaceKeyword);
        var name = Base.Expect(TokenKind.Identifier);
        var parameters = Base.PeekKind() == TokenKind.Hash ? ParseParameterValueAssignment() : null;
        var modport = ParseDotMemberClause();
        return new VirtualInterfaceTypeSyntax(vkw, ikw, name, parameters, modport);
    }

    public TypeReferenceSyntax ParseTypeReference()
    {
        var tkw = Base.Expect(TokenKind.TypeKeyword);
        var op = Base.Expect(TokenKind.OpenParenthesis);
        ExpressionSyntax expr = IsExplicitDataTypeArg() ? ParseDataType(allowImplicit: false) : ParseExpression();
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        return new TypeReferenceSyntax(tkw, op, expr, cp);
    }

    // --- Strengths & Delays ---

    public DriveStrengthSyntax? ParseDriveStrength()
    {
        if (Base.PeekKind() == TokenKind.OpenParenthesis
            && SyntaxFacts.IsDriveStrength(Base.PeekKindAt(1))
            && Base.PeekKindAt(2) == TokenKind.Comma)
        {
            return new DriveStrengthSyntax(
                Base.Consume(),
                Base.Consume(),
                Base.Consume(),
                Base.Consume(),
                Base.Expect(TokenKind.CloseParenthesis));
        }
        return null;
    }

    public NetStrengthSyntax? ParseNetStrength()
    {
        if (Base.PeekKind() != TokenKind.OpenParenthesis) return null;
        var next = Base.PeekKindAt(1);
        if (SyntaxFacts.IsChargeStrength(next))
            return new ChargeStrengthSyntax(Base.Consume(), Base.Consume(), Base.Expect(TokenKind.CloseParenthesis));
        if (SyntaxFacts.IsDriveStrength(next))
        {
            if (Base.PeekKindAt(2) == TokenKind.Comma) return ParseDriveStrength();
            return new PullStrengthSyntax(Base.Consume(), Base.Consume(), Base.Expect(TokenKind.CloseParenthesis));
        }
        return null;
    }

    public TimingControlSyntax? ParseDelay3()
    {
        if (Base.PeekKind() != TokenKind.Hash) return null;
        var hash = Base.Consume();
        if (Base.PeekKind() == TokenKind.OneStep)
            return new OneStepDelaySyntax(hash, Base.Consume());

        if (Base.PeekKind() == TokenKind.OpenParenthesis)
        {
            var op = Base.Consume();
            var d1 = ParseSubExpression(new ExprOptions(AllowMinTypMax: true), 0);
            if (Base.PeekKind() == TokenKind.Comma)
            {
                var c1 = Base.Consume();
                var d2 = ParseSubExpression(new ExprOptions(AllowMinTypMax: true), 0);
                Token c2 = Token.Empty;
                ExpressionSyntax? d3 = null;
                if (Base.PeekKind() == TokenKind.Comma)
                {
                    c2 = Base.Consume();
                    d3 = ParseSubExpression(new ExprOptions(AllowMinTypMax: true), 0);
                }
                var cp = Base.Expect(TokenKind.CloseParenthesis);
                return new Delay3Syntax(hash, op, d1, c1, d2, c2, d3, cp);
            }
            var closeParen = Base.Expect(TokenKind.CloseParenthesis);
            return new DelaySyntax(SyntaxKind.DelayControl, hash, new ParenthesizedExpressionSyntax(op, d1, closeParen));
        }

        return new DelaySyntax(SyntaxKind.DelayControl, hash, ParseDelayValue());
    }

    public ExpressionSyntax ParseDelayValue() => Base.PeekKind() switch
    {
        TokenKind.IntegerLiteral or TokenKind.RealLiteral or TokenKind.TimeLiteral or TokenKind.UnbasedUnsizedLiteral =>
            MakeLiteral(Base.Consume()),
        TokenKind.OneStep =>
            new LiteralExpressionSyntax(SyntaxKind.TimeLiteralExpression, Base.Consume()),
        TokenKind.OpenParenthesis =>
            new ParenthesizedExpressionSyntax(
                Base.Consume(),
                ParseSubExpression(new ExprOptions(AllowMinTypMax: true), 0),
                Base.Expect(TokenKind.CloseParenthesis)),
        _ => ParseName(),
    };

    private static LiteralExpressionSyntax MakeLiteral(Token tok) =>
        new(SyntaxFacts.GetLiteralExpression(tok.Kind), tok);

    // --- Lookahead Disambiguators ---

    public int? ScanQualifiedName(int idx)
    {
        var k = Base.PeekKindAt(idx);
        if (!IsIdentKind(k, idx) && k is not (TokenKind.UnitSystemName or TokenKind.LocalKeyword))
            return null;
        idx++;
        while (true)
        {
            if (Base.PeekKindAt(idx) == TokenKind.Hash && Base.PeekKindAt(idx + 1) == TokenKind.OpenParenthesis)
            {
                int? after = ScanBalancedParens(idx + 1);
                if (after is null) return null;
                idx = after.Value;
            }
            if (Base.PeekKindAt(idx) == TokenKind.DoubleColon)
            {
                idx++;
                if (!IsIdentKind(Base.PeekKindAt(idx), idx)) return null;
                idx++;
            }
            else break;
        }
        return idx;
    }

    public int? ScanBalancedParens(int idx)
    {
        if (Base.PeekKindAt(idx) != TokenKind.OpenParenthesis) return null;
        idx++;
        int depth = 1;
        while (depth > 0)
        {
            switch (Base.PeekKindAt(idx++))
            {
                case TokenKind.EndOfFile: return null;
                case TokenKind.OpenParenthesis: depth++; break;
                case TokenKind.CloseParenthesis: depth--; break;
            }
        }
        return idx;
    }

    public int ScanDimensions(int idx)
    {
        while (Base.PeekKindAt(idx) == TokenKind.OpenBracket)
        {
            idx++;
            int depth = 1;
            while (depth > 0)
            {
                switch (Base.PeekKindAt(idx++))
                {
                    case TokenKind.EndOfFile: return idx;
                    case TokenKind.OpenBracket: depth++; break;
                    case TokenKind.CloseBracket: depth--; break;
                }
            }
        }
        return idx;
    }

    public bool IsHierarchyInstantiation(int startIdx)
    {
        int idx = startIdx;
        if (Base.PeekKindAt(idx) != TokenKind.Identifier) return false;
        idx++;

        if (Base.PeekKindAt(idx) == TokenKind.Hash)
        {
            var afterHash = Base.PeekKindAt(idx + 1);
            if (afterHash == TokenKind.OpenParenthesis)
            {
                int? after = ScanBalancedParens(idx + 1);
                if (after is null) return false;
                idx = after.Value;
                if (Base.PeekKindAt(idx) == TokenKind.DoubleColon) return false;
            }
            else if (afterHash is TokenKind.IntegerLiteral or TokenKind.RealLiteral
                or TokenKind.TimeLiteral or TokenKind.Identifier)
            {
                idx += 2;
            }
            else
            {
                return false;
            }
        }

        if (!IsIdentKind(Base.PeekKindAt(idx), idx)) return false;
        idx = ScanDimensions(idx + 1);
        return Base.PeekKindAt(idx) == TokenKind.OpenParenthesis;
    }

    public bool IsScopedCheckerInstantiation(int startIdx)
    {
        var k = Base.PeekKindAt(startIdx);
        if (k is not (TokenKind.Identifier or TokenKind.UnitSystemName)) return false;
        int? afterQ = ScanQualifiedName(startIdx);
        if (afterQ is null) return false;
        // Must have at least one '::' scope separator
        bool hasScope = false;
        for (int i = startIdx; i < afterQ.Value; i++)
        {
            if (Base.PeekKindAt(i) == TokenKind.DoubleColon)
            {
                hasScope = true;
                break;
            }
        }
        if (!hasScope) return false;
        int idx = afterQ.Value;
        if (Base.PeekKindAt(idx) == TokenKind.Hash && Base.PeekKindAt(idx + 1) == TokenKind.OpenParenthesis)
        {
            int? afterP = ScanBalancedParens(idx + 1);
            if (afterP is null) return false;
            idx = afterP.Value;
        }
        if (Base.PeekKindAt(idx) != TokenKind.Identifier) return false;
        idx = ScanDimensions(idx + 1);
        return Base.PeekKindAt(idx) == TokenKind.OpenParenthesis;
    }

    public bool IsVariableDeclaration()
    {
        int idx = 0;
        while (SyntaxFacts.IsDeclarationModifier(Base.PeekKindAt(idx)))
        {
            if (Base.PeekKindAt(idx) == TokenKind.VarKeyword) return true;
            idx++;
        }

        var k = Base.PeekKindAt(idx);
        if (SyntaxFacts.GetIntegerType(k) != SyntaxKind.Unknown
            || SyntaxFacts.GetKeywordType(k) != SyntaxKind.Unknown
            || k is TokenKind.StructKeyword or TokenKind.UnionKeyword or TokenKind.EnumKeyword or TokenKind.VirtualKeyword)
        {
            return Base.PeekKindAt(idx + 1) != TokenKind.Apostrophe;
        }

        if (k == TokenKind.TypeKeyword && Base.PeekKindAt(idx + 1) == TokenKind.OpenParenthesis)
            return ScanBalancedParens(idx + 1) is int after && IsIdentKind(Base.PeekKindAt(after), after);

        if ((IsIdentKind(k, idx) || k == TokenKind.UnitSystemName) && ScanQualifiedName(idx) is int afterNameOnly)
        {
            int afterType = ScanDimensions(afterNameOnly);
            if (IsIdentKind(Base.PeekKindAt(afterType), afterType))
            {
                if (idx == 0 && IsHierarchyInstantiation(0)) return false;
                int afterName = ScanDimensions(afterType + 1);
                return Base.PeekKindAt(afterName) is TokenKind.Semicolon or TokenKind.Comma or TokenKind.Equals;
            }
        }
        return false;
    }
}
