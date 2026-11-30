using Slang.Diagnostics;
using Slang.Syntax;

namespace Slang.Parsing;

public sealed partial class Parser
{
    public MemberSyntax? ParseMember()
    {
        if (!Base.EnterRecursion()) return null;
        var attributes = ParseAttributes();
        var result = ParseMemberInner(attributes);
        Base.LeaveRecursion();
        return result;
    }

    private MemberSyntax? ParseMemberInner(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kind = Base.PeekKind();
        if (kind == TokenKind.EndOfFile || SyntaxFacts.IsEndKeyword(kind))
            return null;

        switch (kind)
        {
            case TokenKind.Semicolon:
                return new EmptyMemberSyntax(attributes, TokenList.Empty, Base.Consume());

            case TokenKind.ModuleKeyword or TokenKind.MacromoduleKeyword
                or TokenKind.InterfaceKeyword or TokenKind.ProgramKeyword or TokenKind.PackageKeyword:
                if (kind == TokenKind.InterfaceKeyword && Base.PeekKindAt(1) == TokenKind.ClassKeyword)
                    return ParseClassDeclaration(attributes);
                if (kind == TokenKind.ProgramKeyword && Base.PeekKindAt(1) == TokenKind.Semicolon)
                    return ParseAnonymousProgram(attributes);
                return ParseModuleDeclaration(attributes);

            case TokenKind.ClassKeyword:
                return ParseClassDeclaration(attributes);
            case TokenKind.VirtualKeyword when Base.PeekKindAt(1) == TokenKind.ClassKeyword:
                return ParseClassDeclaration(attributes);

            case TokenKind.FunctionKeyword or TokenKind.TaskKeyword:
                return ParseFunctionDeclaration(attributes);
            case TokenKind.ParameterKeyword or TokenKind.LocalParamKeyword:
                return ParseParameterDeclarationStatement(attributes);
            case TokenKind.SpecParamKeyword:
                return ParseSpecparamDeclaration(attributes);
            case TokenKind.DefParamKeyword:
                return ParseDefparam(attributes);
            case TokenKind.TypedefKeyword:
                return ParseTypedefDeclaration(attributes);
            case TokenKind.NetTypeKeyword:
                return ParseNetTypeDeclaration(attributes);
            case TokenKind.ImportKeyword:
                return Base.PeekKindAt(1) == TokenKind.StringLiteral
                    ? ParseDpiImport(attributes)
                    : ParsePackageImportDeclaration(attributes);
            case TokenKind.ExportKeyword:
                return Base.PeekKindAt(1) == TokenKind.StringLiteral
                    ? ParseDpiExport(attributes)
                    : ParsePackageExportDeclaration(attributes);
            case TokenKind.AssignKeyword:
                return ParseContinuousAssign(attributes);
            case TokenKind.AliasKeyword:
                return ParseNetAlias(attributes);
            case TokenKind.InitialKeyword or TokenKind.FinalKeyword or TokenKind.AlwaysKeyword
                or TokenKind.AlwaysCombKeyword or TokenKind.AlwaysFFKeyword or TokenKind.AlwaysLatchKeyword:
                return ParseProceduralBlock(attributes);
            case TokenKind.GenVarKeyword:
                return ParseGenvarDeclaration(attributes);
            case TokenKind.GenerateKeyword:
                return ParseGenerateRegion(attributes);
            case TokenKind.ForKeyword:
                return ParseLoopGenerate(attributes);
            case TokenKind.IfKeyword:
                return ParseIfGenerate(attributes);
            case TokenKind.CaseKeyword:
                return ParseCaseGenerate(attributes);
            case TokenKind.BeginKeyword:
                return ParseGenerateBlock(attributes, null);
            case TokenKind.TimeUnitKeyword or TokenKind.TimePrecisionKeyword:
                return ParseTimeUnitsDeclaration(attributes);
            case TokenKind.ModPortKeyword:
                return ParseModportDeclaration(attributes);
            case TokenKind.ClockingKeyword or TokenKind.GlobalKeyword:
                return ParseClockingDeclaration(attributes);
            case TokenKind.DefaultKeyword:
                var next = Base.PeekKindAt(1);
                if (next == TokenKind.ClockingKeyword)
                {
                    if (Base.PeekKindAt(2) == TokenKind.Identifier && Base.PeekKindAt(3) == TokenKind.Semicolon)
                    {
                        return new DefaultClockingReferenceSyntax(
                            attributes, Base.Consume(), Base.Consume(), Base.Consume(), Base.Consume());
                    }
                    return ParseClockingDeclaration(attributes);
                }
                if (next == TokenKind.DisableKeyword)
                {
                    return new DefaultDisableDeclarationSyntax(
                        attributes, Base.Consume(), Base.Consume(),
                        Base.Expect(TokenKind.IffKeyword), ParseExpression(), Base.Expect(TokenKind.Semicolon));
                }
                return null;

            case TokenKind.CoverGroupKeyword:
                return ParseCovergroupDeclaration(attributes);
            case TokenKind.PropertyKeyword:
                return ParsePropertyDeclaration(attributes);
            case TokenKind.SequenceKeyword:
                return ParseSequenceDeclaration(attributes);
            case TokenKind.CheckerKeyword:
                return ParseCheckerDeclaration(attributes);
            case TokenKind.LetKeyword:
                return ParseLetDeclaration(attributes);
            case TokenKind.ConstraintKeyword:
                return ParseConstraintDeclaration(attributes, TokenList.Empty);
            case TokenKind.BindKeyword:
                return ParseBindDirective(attributes);
            case TokenKind.SpecifyKeyword:
                return ParseSpecifyBlock(attributes);
            case TokenKind.PrimitiveKeyword:
                return ParseUdpDeclaration(attributes);
            case TokenKind.ConfigKeyword:
                return ParseConfigDeclaration(attributes);
            case TokenKind.ExternKeyword:
                return ParseExternMember(attributes);
            case TokenKind.AssertKeyword or TokenKind.AssumeKeyword or TokenKind.CoverKeyword
                or TokenKind.RestrictKeyword or TokenKind.ExpectKeyword:
                return ParseAssertionMember(attributes, null);
            case TokenKind.SystemIdentifier:
                return ParseElabSystemTask(attributes);
            case var k when SyntaxFacts.IsPortDirection(k):
                return ParsePortDeclaration(attributes);
            case var k when SyntaxFacts.IsNetType(k):
                return ParseNetDeclaration(attributes);
            case var k when SyntaxFacts.IsGateType(k):
                return ParsePrimitiveInstantiation(attributes);

            case TokenKind.Identifier when Base.PeekKindAt(1) == TokenKind.Colon:
                var label = ParseNamedLabel();
                return Base.PeekKind() switch
                {
                    TokenKind.BeginKeyword => ParseGenerateBlock(attributes, label),
                    TokenKind.AssertKeyword or TokenKind.AssumeKeyword or TokenKind.CoverKeyword
                        or TokenKind.RestrictKeyword or TokenKind.ExpectKeyword =>
                        ParseAssertionMember(attributes, label),
                    _ => ParseMemberInner(attributes),
                };

            case TokenKind.StaticKeyword when Base.PeekKindAt(1) == TokenKind.ConstraintKeyword:
                return ParseConstraintDeclaration(attributes, new TokenList([Base.Consume()]));

            default:
                if (IsHierarchyInstantiation(0))
                    return ParseHierarchyInstantiation(attributes);
                if (IsVariableDeclaration())
                    return ParseDataDeclaration(attributes);
                if (kind == TokenKind.Identifier && Base.PeekKindAt(1) == TokenKind.Hash)
                {
                    var netType = Base.Consume();
                    if (ParseDelay3() is TimingControlSyntax delay)
                    {
                        return new UserDefinedNetDeclarationSyntax(
                            attributes, netType, delay, ParseDeclarators(), Base.Expect(TokenKind.Semicolon));
                    }
                }
                return null;
        }
    }

    // --- Modules, Interfaces, Programs, Packages ---

    private ModuleDeclarationSyntax ParseModuleDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var startKw = Base.PeekKind();
        var declKind = SyntaxFacts.GetModuleDeclarationKind(startKw);
        var endKind = SyntaxFacts.GetModuleEndKind(startKw);

        var header = ParseModuleHeader();
        if (declKind == SyntaxKind.PackageDeclaration)
            Meta.PackageNames.Add(header.Name.ValueText);
        else
            Meta.ModuleNames.Add(header.Name.ValueText);

        List<MemberSyntax> members = [];
        while (!Base.IsAtEnd && Base.PeekKind() != endKind)
        {
            if (ParseMember() is MemberSyntax m)
                members.Add(m);
            else
            {
                Base.AddDiag(DiagCode.ExpectedMember, Base.Peek().Location);
                Base.SkipToken();
            }
        }

        var endMod = Base.Expect(endKind);
        var blockName = ParseNamedBlockClause();
        return new ModuleDeclarationSyntax(declKind, attributes, header, new SyntaxList<MemberSyntax>(members), endMod, blockName);
    }

    public ModuleHeaderSyntax ParseModuleHeader()
    {
        var kw = Base.Consume();
        var kind = SyntaxFacts.GetModuleHeaderKind(kw.Kind);
        Token lifetime = SyntaxFacts.IsLifetimeModifier(Base.PeekKind()) ? Base.Consume() : Token.Empty;
        var name = Base.Expect(TokenKind.Identifier);

        List<PackageImportDeclarationSyntax> imports = [];
        while (Base.PeekKind() == TokenKind.ImportKeyword)
            imports.Add(ParsePackageImportDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty));

        ParameterPortListSyntax? parameters = Base.PeekKind() == TokenKind.Hash ? ParseParameterPortList() : null;
        PortListSyntax? ports = Base.PeekKind() == TokenKind.OpenParenthesis ? ParsePortList() : null;
        var semi = Base.Expect(TokenKind.Semicolon);
        return new ModuleHeaderSyntax(kind, kw, lifetime, name, new SyntaxList<PackageImportDeclarationSyntax>(imports), parameters, ports, semi);
    }

    public ParameterPortListSyntax ParseParameterPortList()
    {
        var hash = Base.Expect(TokenKind.Hash);
        var op = Base.Expect(TokenKind.OpenParenthesis);
        List<SyntaxElement<ParameterDeclarationBaseSyntax>> decls = [];
        if (Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
            {
                decls.Add(ParseParameterDeclaration(inPortList: true));
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) decls.Add(comma);
                else break;
            }
        }
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        return new ParameterPortListSyntax(hash, op, new SeparatedSyntaxList<ParameterDeclarationBaseSyntax>(decls), cp);
    }

    private PortListSyntax ParsePortList()
    {
        if (Base.PeekKindAt(1) == TokenKind.Dot
            && Base.PeekKindAt(2) == TokenKind.Star
            && Base.PeekKindAt(3) == TokenKind.CloseParenthesis)
        {
            return new WildcardPortListSyntax(Base.Consume(), Base.Consume(), Base.Consume(), Base.Consume());
        }

        if (Base.PeekKindAt(1) == TokenKind.CloseParenthesis)
            return new AnsiPortListSyntax(Base.Consume(), SeparatedSyntaxList<MemberSyntax>.Empty, Base.Consume());

        return IsAnsiPortList() ? ParseAnsiPortList() : ParseNonAnsiPortList();
    }

    private bool IsAnsiPortList()
    {
        int idx = 1;
        while (Base.PeekKindAt(idx) == TokenKind.OpenParenthesis && Base.PeekKindAt(idx + 1) == TokenKind.Star)
        {
            if (ScanBalancedParens(idx) is not int after) break;
            idx = after;
        }
        var k = Base.PeekKindAt(idx);
        if (SyntaxFacts.IsPortDirection(k)
            || SyntaxFacts.IsNetType(k)
            || k is TokenKind.VarKeyword or TokenKind.InterfaceKeyword or TokenKind.ConstKeyword
            || SyntaxFacts.GetIntegerType(k) != SyntaxKind.Unknown
            || SyntaxFacts.GetKeywordType(k) != SyntaxKind.Unknown
            || k is TokenKind.StructKeyword or TokenKind.UnionKeyword or TokenKind.EnumKeyword)
        {
            return true;
        }

        if (k is TokenKind.Identifier or TokenKind.UnitSystemName && ScanQualifiedName(idx) is int afterQ)
        {
            var next = Base.PeekKindAt(afterQ);
            if (next == TokenKind.Dot
                && Base.PeekKindAt(afterQ + 1) == TokenKind.Identifier
                && Base.PeekKindAt(afterQ + 2) == TokenKind.Identifier)
                return true;
            if (next == TokenKind.Identifier)
                return true;
        }
        return false;
    }

    public AnsiPortListSyntax ParseAnsiPortList()
    {
        var op = Base.Expect(TokenKind.OpenParenthesis);
        List<SyntaxElement<MemberSyntax>> ports = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            var attrs = ParseAttributes();
            ports.Add(ParseAnsiPort(attrs));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma)
            {
                ports.Add(comma);
                if (Base.PeekKind() == TokenKind.CloseParenthesis) break;
            }
            else break;
        }
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        return new AnsiPortListSyntax(op, new SeparatedSyntaxList<MemberSyntax>(ports), cp);
    }

    private MemberSyntax ParseAnsiPort(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        bool dirAhead = SyntaxFacts.IsPortDirection(Base.PeekKind())
            ? Base.PeekKindAt(1) == TokenKind.Dot
            : Base.PeekKind() == TokenKind.Dot;
        if (dirAhead)
        {
            Token dir = SyntaxFacts.IsPortDirection(Base.PeekKind()) ? Base.Consume() : Token.Empty;
            var dot = Base.Expect(TokenKind.Dot);
            var name = Base.Expect(TokenKind.Identifier);
            var op = Base.Expect(TokenKind.OpenParenthesis);
            ExpressionSyntax? expr = Base.PeekKind() == TokenKind.CloseParenthesis ? null : ParseExpression();
            var cp = Base.Expect(TokenKind.CloseParenthesis);
            return new ExplicitAnsiPortSyntax(attributes, dir, dot, name, op, expr, cp);
        }

        return new ImplicitAnsiPortSyntax(attributes, ParsePortHeader(isAnsi: true), ParseDeclarator());
    }

    private PortHeaderSyntax ParsePortHeader(bool isAnsi)
    {
        var k = Base.PeekKind();
        if (k == TokenKind.InterfaceKeyword)
            return new InterfacePortHeaderSyntax(Base.Consume(), ParseDotMemberClause());
        if (isAnsi && k == TokenKind.Identifier && Base.PeekKindAt(1) == TokenKind.Dot && Base.PeekKindAt(2) == TokenKind.Identifier)
            return new InterfacePortHeaderSyntax(Base.Consume(), ParseDotMemberClause());

        var constKw = Base.ConsumeIfOrEmpty(TokenKind.ConstKeyword);
        Token dir = SyntaxFacts.IsPortDirection(Base.PeekKind()) ? Base.Consume() : Token.Empty;

        if (dir.Kind == TokenKind.RefKeyword || Base.PeekKind() == TokenKind.VarKeyword || !constKw.IsEmpty)
        {
            var staticKw = Base.ConsumeIfOrEmpty(TokenKind.StaticKeyword);
            var varKw = Base.ConsumeIfOrEmpty(TokenKind.VarKeyword);
            return new VariablePortHeaderSyntax(constKw, dir, staticKw, varKw, ParsePortDataType());
        }

        if (SyntaxFacts.IsNetType(Base.PeekKind()))
            return new NetPortHeaderSyntax(dir, Base.Consume(), ParsePortDataType());

        return new VariablePortHeaderSyntax(constKw, dir, Token.Empty, Token.Empty, ParsePortDataType());
    }

    private DataTypeSyntax ParsePortDataType()
    {
        if (Base.PeekKind() == TokenKind.Identifier)
        {
            if (ScanQualifiedName(0) is int afterName && Base.PeekKindAt(ScanDimensions(afterName)) == TokenKind.Identifier)
                return ParseDataType(allowImplicit: false);
            return new ImplicitTypeSyntax(Token.Empty, SyntaxList<VariableDimensionSyntax>.Empty, Token.Empty);
        }
        return ParseDataType(allowImplicit: true);
    }

    public DotMemberClauseSyntax? ParseDotMemberClause() =>
        Base.PeekKind() == TokenKind.Dot
            ? new DotMemberClauseSyntax(Base.Consume(), Base.Expect(TokenKind.Identifier))
            : null;

    private NonAnsiPortListSyntax ParseNonAnsiPortList()
    {
        var op = Base.Expect(TokenKind.OpenParenthesis);
        List<SyntaxElement<NonAnsiPortSyntax>> ports = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            var k = Base.PeekKind();
            if (k == TokenKind.Comma)
            {
                ports.Add(new EmptyNonAnsiPortSyntax(Token.Empty));
                ports.Add(Base.Consume());
                continue;
            }
            if (k == TokenKind.Dot)
            {
                var dot = Base.Consume();
                var name = Base.Expect(TokenKind.Identifier);
                var op2 = Base.Expect(TokenKind.OpenParenthesis);
                PortExpressionSyntax? expr = Base.PeekKind() == TokenKind.CloseParenthesis ? null : ParsePortExpression();
                var cp2 = Base.Expect(TokenKind.CloseParenthesis);
                ports.Add(new ExplicitNonAnsiPortSyntax(dot, name, op2, expr, cp2));
            }
            else
            {
                ports.Add(new ImplicitNonAnsiPortSyntax(ParsePortExpression()));
            }
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) ports.Add(comma);
            else break;
        }
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        return new NonAnsiPortListSyntax(op, new SeparatedSyntaxList<NonAnsiPortSyntax>(ports), cp);
    }

    private PortExpressionSyntax ParsePortExpression()
    {
        if (Base.PeekKind() == TokenKind.OpenBrace)
        {
            var ob = Base.Consume();
            List<SyntaxElement<PortReferenceSyntax>> refs = [];
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseBrace)
            {
                refs.Add(ParsePortReference());
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) refs.Add(comma);
                else break;
            }
            return new PortConcatenationSyntax(ob, new SeparatedSyntaxList<PortReferenceSyntax>(refs), Base.Expect(TokenKind.CloseBrace));
        }
        return ParsePortReference();
    }

    private PortReferenceSyntax ParsePortReference()
    {
        var name = Base.Expect(TokenKind.Identifier);
        ElementSelectSyntax? sel = Base.PeekKind() == TokenKind.OpenBracket ? ParseElementSelect() : null;
        return new PortReferenceSyntax(name, sel);
    }

    private AnonymousProgramSyntax ParseAnonymousProgram(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.ProgramKeyword);
        var semi = Base.Expect(TokenKind.Semicolon);
        List<MemberSyntax> members = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndProgramKeyword)
        {
            if (ParseMember() is MemberSyntax m) members.Add(m);
            else Base.SkipToken();
        }
        return new AnonymousProgramSyntax(attributes, kw, semi, new SyntaxList<MemberSyntax>(members), Base.Expect(TokenKind.EndProgramKeyword));
    }

    // --- Parameters, Data, Nets, Typedefs, Ports, Imports ---

    public ParameterDeclarationStatementSyntax ParseParameterDeclarationStatement(SyntaxList<AttributeInstanceSyntax> attributes) =>
        new(attributes, ParseParameterDeclaration(inPortList: false), Base.Expect(TokenKind.Semicolon));

    private ParameterDeclarationBaseSyntax ParseParameterDeclaration(bool inPortList)
    {
        Token kw = Base.PeekKind() is TokenKind.ParameterKeyword or TokenKind.LocalParamKeyword ? Base.Consume() : Token.Empty;

        if (Base.PeekKind() == TokenKind.TypeKeyword && Base.PeekKindAt(1) != TokenKind.OpenParenthesis)
        {
            var typeKw = Base.Consume();
            var restriction = ParseForwardTypeRestriction();
            List<SyntaxElement<TypeAssignmentSyntax>> decls = [];
            while (true)
            {
                var name = Base.Expect(TokenKind.Identifier);
                EqualsTypeClauseSyntax? assign = Base.PeekKind() == TokenKind.Equals
                    ? new EqualsTypeClauseSyntax(Base.Consume(), ParseDataType(allowImplicit: false))
                    : null;
                decls.Add(new TypeAssignmentSyntax(name, assign));
                if (!inPortList && Base.PeekKind() == TokenKind.Comma) decls.Add(Base.Consume());
                else break;
            }
            return new TypeParameterDeclarationSyntax(kw, typeKw, restriction, new SeparatedSyntaxList<TypeAssignmentSyntax>(decls));
        }

        var dt = ParsePortDataType();
        var declarators = inPortList
            ? new SeparatedSyntaxList<DeclaratorSyntax>([ParseDeclarator()])
            : ParseDeclarators();
        return new ParameterDeclarationSyntax(kw, dt, declarators);
    }

    public DataDeclarationSyntax ParseDataDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        List<Token> mods = [];
        while (SyntaxFacts.IsDeclarationModifier(Base.PeekKind()))
            mods.Add(Base.Consume());
        return new DataDeclarationSyntax(
            attributes, new TokenList(mods), ParsePortDataType(), ParseDeclarators(), Base.Expect(TokenKind.Semicolon));
    }

    private NetDeclarationSyntax ParseNetDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var netType = Base.Consume();
        var strength = ParseNetStrength();
        Token expansionHint = Base.PeekKind() is TokenKind.VectoredKeyword or TokenKind.ScalaredKeyword ? Base.Consume() : Token.Empty;
        var dt = ParsePortDataType();
        var delay = ParseDelay3();
        var decls = ParseDeclarators();
        var semi = Base.Expect(TokenKind.Semicolon);
        return new NetDeclarationSyntax(attributes, netType, strength, expansionHint, dt, delay, decls, semi);
    }

    public MemberSyntax ParseTypedefDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var typedefKw = Base.Expect(TokenKind.TypedefKeyword);
        if (TryParseForwardTypedef(attributes, typedefKw) is MemberSyntax fwd)
            return fwd;
        var dt = ParseDataType(allowImplicit: false);
        var name = Base.Expect(TokenKind.Identifier);
        var dims = ParseVariableDimensions();
        var semi = Base.Expect(TokenKind.Semicolon);
        return new TypedefDeclarationSyntax(attributes, typedefKw, dt, name, dims, semi);
    }

    private MemberSyntax? TryParseForwardTypedef(SyntaxList<AttributeInstanceSyntax> attributes, Token typedefKw)
    {
        var k = Base.PeekKind();
        if (k == TokenKind.Identifier && Base.PeekKindAt(1) == TokenKind.Semicolon)
            return new ForwardTypedefDeclarationSyntax(attributes, typedefKw, null, Base.Consume(), Base.Consume());

        bool isForward = k switch
        {
            TokenKind.ClassKeyword => true,
            TokenKind.InterfaceKeyword when Base.PeekKindAt(1) == TokenKind.ClassKeyword => true,
            TokenKind.EnumKeyword or TokenKind.StructKeyword or TokenKind.UnionKeyword =>
                Base.PeekKindAt(1) == TokenKind.Identifier && Base.PeekKindAt(2) == TokenKind.Semicolon,
            _ => false,
        };
        if (!isForward) return null;
        return new ForwardTypedefDeclarationSyntax(
            attributes, typedefKw, ParseForwardTypeRestriction(),
            Base.Expect(TokenKind.Identifier), Base.Expect(TokenKind.Semicolon));
    }

    private ForwardTypeRestrictionSyntax? ParseForwardTypeRestriction() => Base.PeekKind() switch
    {
        TokenKind.InterfaceKeyword when Base.PeekKindAt(1) == TokenKind.ClassKeyword =>
            new ForwardTypeRestrictionSyntax(Base.Consume(), Base.Consume()),
        TokenKind.ClassKeyword or TokenKind.StructKeyword or TokenKind.UnionKeyword or TokenKind.EnumKeyword =>
            new ForwardTypeRestrictionSyntax(Base.Consume(), Token.Empty),
        _ => null,
    };

    private NetTypeDeclarationSyntax ParseNetTypeDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.NetTypeKeyword);
        var dt = ParseDataType(allowImplicit: false);
        var name = Base.Expect(TokenKind.Identifier);
        WithFunctionClauseSyntax? withFn = Base.PeekKind() == TokenKind.WithKeyword
            ? new WithFunctionClauseSyntax(Base.Consume(), ParseName())
            : null;
        return new NetTypeDeclarationSyntax(attributes, kw, dt, name, withFn, Base.Expect(TokenKind.Semicolon));
    }

    private PortDeclarationSyntax ParsePortDeclaration(SyntaxList<AttributeInstanceSyntax> attributes) =>
        new(attributes, ParsePortHeader(isAnsi: false), ParseDeclarators(), Base.Expect(TokenKind.Semicolon));

    public PackageImportDeclarationSyntax ParsePackageImportDeclaration(SyntaxList<AttributeInstanceSyntax> attributes) =>
        new(attributes, Base.Expect(TokenKind.ImportKeyword), ParsePackageImportItems(), Base.Expect(TokenKind.Semicolon));

    private MemberSyntax ParsePackageExportDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.ExportKeyword);
        if (Base.PeekKind() == TokenKind.Star && Base.PeekKindAt(1) == TokenKind.DoubleColon && Base.PeekKindAt(2) == TokenKind.Star)
        {
            return new PackageExportAllDeclarationSyntax(
                attributes, kw, Base.Consume(), Base.Consume(), Base.Consume(), Base.Expect(TokenKind.Semicolon));
        }
        return new PackageExportDeclarationSyntax(attributes, kw, ParsePackageImportItems(), Base.Expect(TokenKind.Semicolon));
    }

    private SeparatedSyntaxList<PackageImportItemSyntax> ParsePackageImportItems()
    {
        List<SyntaxElement<PackageImportItemSyntax>> items = [];
        while (true)
        {
            var pkg = Base.Expect(TokenKind.Identifier);
            var dc = Base.Expect(TokenKind.DoubleColon);
            var item = Base.PeekKind() == TokenKind.Star ? Base.Consume() : Base.Expect(TokenKind.Identifier);
            items.Add(new PackageImportItemSyntax(pkg, dc, item));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) items.Add(comma);
            else break;
        }
        return new SeparatedSyntaxList<PackageImportItemSyntax>(items);
    }

    // --- Continuous Assign, Alias, Procedural Blocks ---

    private ContinuousAssignSyntax ParseContinuousAssign(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var assign = Base.Expect(TokenKind.AssignKeyword);
        var strength = ParseDriveStrength();
        var delay = ParseDelay3();
        var first = ParseExpressionOrAssignment();
        SeparatedSyntaxList<ExpressionSyntax> assignments;
        if (Base.PeekKind() != TokenKind.Comma)
        {
            assignments = new SeparatedSyntaxList<ExpressionSyntax>([first]);
        }
        else
        {
            List<SyntaxElement<ExpressionSyntax>> list = [with(capacity: 4), first];
            while (Base.ConsumeIf(TokenKind.Comma) is Token comma)
            {
                list.Add(comma);
                list.Add(ParseExpressionOrAssignment());
            }
            assignments = new SeparatedSyntaxList<ExpressionSyntax>(list);
        }
        return new ContinuousAssignSyntax(attributes, assign, strength, delay, assignments, Base.Expect(TokenKind.Semicolon));
    }

    private NetAliasSyntax ParseNetAlias(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.AliasKeyword);
        List<SyntaxElement<ExpressionSyntax>> nets = [];
        while (true)
        {
            nets.Add(ParseExpression());
            if (Base.ConsumeIf(TokenKind.Equals) is Token eq) nets.Add(eq);
            else break;
        }
        return new NetAliasSyntax(attributes, kw, new SeparatedSyntaxList<ExpressionSyntax>(nets), Base.Expect(TokenKind.Semicolon));
    }

    private ProceduralBlockSyntax ParseProceduralBlock(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Consume();
        return new ProceduralBlockSyntax(SyntaxFacts.GetProceduralBlockKind(kw.Kind), attributes, kw, ParseStatement());
    }

    // --- Generate Constructs ---

    private GenvarDeclarationSyntax ParseGenvarDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.GenVarKeyword);
        List<SyntaxElement<IdentifierNameSyntax>> ids = [];
        while (true)
        {
            ids.Add(new IdentifierNameSyntax(Base.Expect(TokenKind.Identifier)));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) ids.Add(comma);
            else break;
        }
        return new GenvarDeclarationSyntax(attributes, kw, new SeparatedSyntaxList<IdentifierNameSyntax>(ids), Base.Expect(TokenKind.Semicolon));
    }

    private GenerateRegionSyntax ParseGenerateRegion(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.GenerateKeyword);
        List<MemberSyntax> members = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndGenerateKeyword)
        {
            if (ParseMember() is MemberSyntax m) members.Add(m);
            else Base.SkipToken();
        }
        return new GenerateRegionSyntax(attributes, kw, new SyntaxList<MemberSyntax>(members), Base.Expect(TokenKind.EndGenerateKeyword));
    }

    private GenerateBlockSyntax ParseGenerateBlock(SyntaxList<AttributeInstanceSyntax> attributes, NamedLabelSyntax? label)
    {
        var begin = Base.Expect(TokenKind.BeginKeyword);
        var beginName = ParseNamedBlockClause();
        List<MemberSyntax> members = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndKeyword)
        {
            if (ParseMember() is MemberSyntax m) members.Add(m);
            else Base.SkipToken();
        }
        var end = Base.Expect(TokenKind.EndKeyword);
        var endName = ParseNamedBlockClause();
        return new GenerateBlockSyntax(attributes, label, begin, beginName, new SyntaxList<MemberSyntax>(members), end, endName);
    }

    private LoopGenerateSyntax ParseLoopGenerate(SyntaxList<AttributeInstanceSyntax> attributes) =>
        new(attributes,
            Base.Expect(TokenKind.ForKeyword),
            Base.Expect(TokenKind.OpenParenthesis),
            Base.ConsumeIfOrEmpty(TokenKind.GenVarKeyword),
            Base.Expect(TokenKind.Identifier),
            Base.Expect(TokenKind.Equals),
            ParseExpression(),
            Base.Expect(TokenKind.Semicolon),
            ParseExpression(),
            Base.Expect(TokenKind.Semicolon),
            ParseExpressionOrAssignment(),
            Base.Expect(TokenKind.CloseParenthesis),
            ParseGenerateItem());

    private IfGenerateSyntax ParseIfGenerate(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.IfKeyword);
        var op = Base.Expect(TokenKind.OpenParenthesis);
        var cond = ParseExpression();
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        var block = ParseGenerateItem();
        ElseClauseSyntax? elseClause = Base.PeekKind() == TokenKind.ElseKeyword
            ? new ElseClauseSyntax(Base.Consume(), ParseGenerateItem())
            : null;
        return new IfGenerateSyntax(attributes, kw, op, cond, cp, block, elseClause);
    }

    private CaseGenerateSyntax ParseCaseGenerate(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.CaseKeyword);
        var op = Base.Expect(TokenKind.OpenParenthesis);
        var cond = ParseExpression();
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        List<CaseItemSyntax> items = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndCaseKeyword)
        {
            if (Base.PeekKind() == TokenKind.DefaultKeyword)
            {
                items.Add(new DefaultCaseItemSyntax(Base.Consume(), Base.ConsumeIfOrEmpty(TokenKind.Colon), ParseGenerateItem()));
            }
            else
            {
                var exprs = ParseExpressionList(TokenKind.Colon);
                var colon = Base.Expect(TokenKind.Colon);
                items.Add(new StandardCaseItemSyntax(exprs, colon, ParseGenerateItem()));
            }
        }
        return new CaseGenerateSyntax(attributes, kw, op, cond, cp, new SyntaxList<CaseItemSyntax>(items), Base.Expect(TokenKind.EndCaseKeyword));
    }

    private MemberSyntax ParseGenerateItem() =>
        ParseMember() ?? new EmptyMemberSyntax(
            SyntaxList<AttributeInstanceSyntax>.Empty, TokenList.Empty,
            Token.Missing(TokenKind.Semicolon, Base.Peek().Location));

    // --- Instantiations ---

    private HierarchyInstantiationSyntax ParseHierarchyInstantiation(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var type = Base.Expect(TokenKind.Identifier);
        ParameterValueAssignmentSyntax? parameters = Base.PeekKind() == TokenKind.Hash ? ParseParameterValueAssignment() : null;
        var instances = ParseHierarchicalInstances();
        return new HierarchyInstantiationSyntax(attributes, type, parameters, instances, Base.Expect(TokenKind.Semicolon));
    }

    private PrimitiveInstantiationSyntax ParsePrimitiveInstantiation(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var type = Base.Consume();
        var strength = ParseNetStrength();
        var delay = ParseDelay3();
        var instances = ParseHierarchicalInstances();
        return new PrimitiveInstantiationSyntax(attributes, type, strength, delay, instances, Base.Expect(TokenKind.Semicolon));
    }

    private SeparatedSyntaxList<HierarchicalInstanceSyntax> ParseHierarchicalInstances()
    {
        List<SyntaxElement<HierarchicalInstanceSyntax>> instances = [];
        while (true)
        {
            InstanceNameSyntax? decl = Base.PeekKind() == TokenKind.Identifier
                ? new InstanceNameSyntax(Base.Consume(), ParseVariableDimensions())
                : null;
            var op = Base.Expect(TokenKind.OpenParenthesis);
            var conns = ParsePortConnections();
            var cp = Base.Expect(TokenKind.CloseParenthesis);
            instances.Add(new HierarchicalInstanceSyntax(decl, op, conns, cp));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) instances.Add(comma);
            else break;
        }
        return new SeparatedSyntaxList<HierarchicalInstanceSyntax>(instances);
    }

    private SeparatedSyntaxList<PortConnectionSyntax> ParsePortConnections()
    {
        if (Base.PeekKind() == TokenKind.CloseParenthesis)
            return SeparatedSyntaxList<PortConnectionSyntax>.Empty;

        List<SyntaxElement<PortConnectionSyntax>> conns = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            if (Base.PeekKind() == TokenKind.Comma)
            {
                conns.Add(new EmptyPortConnectionSyntax(SyntaxList<AttributeInstanceSyntax>.Empty, Token.Empty));
                conns.Add(Base.Consume());
                if (Base.PeekKind() == TokenKind.CloseParenthesis)
                {
                    conns.Add(new EmptyPortConnectionSyntax(SyntaxList<AttributeInstanceSyntax>.Empty, Token.Empty));
                    break;
                }
                continue;
            }

            var attrs = ParseAttributes();
            if (Base.PeekKind() == TokenKind.Dot)
            {
                var dot = Base.Consume();
                if (Base.PeekKind() == TokenKind.Star)
                {
                    conns.Add(new WildcardPortConnectionSyntax(attrs, dot, Base.Consume()));
                }
                else
                {
                    var name = Base.Expect(TokenKind.Identifier);
                    Token op = Token.Empty, cp = Token.Empty;
                    PropertyExprSyntax? expr = null;
                    if (Base.PeekKind() == TokenKind.OpenParenthesis)
                    {
                        op = Base.Consume();
                        if (Base.PeekKind() != TokenKind.CloseParenthesis)
                            expr = ParsePropertyExpr();
                        cp = Base.Expect(TokenKind.CloseParenthesis);
                    }
                    conns.Add(new NamedPortConnectionSyntax(attrs, dot, name, op, expr, cp));
                }
            }
            else
            {
                conns.Add(new OrderedPortConnectionSyntax(attrs, ParsePropertyExpr()));
            }

            if (Base.ConsumeIf(TokenKind.Comma) is Token comma)
            {
                conns.Add(comma);
                if (Base.PeekKind() == TokenKind.CloseParenthesis)
                {
                    conns.Add(new EmptyPortConnectionSyntax(SyntaxList<AttributeInstanceSyntax>.Empty, Token.Empty));
                    break;
                }
            }
            else break;
        }
        return new SeparatedSyntaxList<PortConnectionSyntax>(conns);
    }

    // --- Functions & Tasks ---

    private FunctionDeclarationSyntax ParseFunctionDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        bool isTask = Base.PeekKind() == TokenKind.TaskKeyword;
        var proto = ParseFunctionPrototype();
        var semi = Base.Expect(TokenKind.Semicolon);
        var endKind = isTask ? TokenKind.EndTaskKeyword : TokenKind.EndFunctionKeyword;

        List<SyntaxNode> items = [];
        while (!Base.IsAtEnd && Base.PeekKind() != endKind)
        {
            if (SyntaxFacts.IsPortDirection(Base.PeekKind()))
                items.Add(ParsePortDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty));
            else
            {
                var chunk = ParseBlockItems(k => k == endKind || SyntaxFacts.IsPortDirection(k));
                items.AddRange(chunk.Items);
                if (!Base.IsAtEnd && Base.PeekKind() != endKind && !SyntaxFacts.IsPortDirection(Base.PeekKind()))
                    Base.SkipToken();
            }
        }
        var end = Base.Expect(endKind);
        var endBlockName = ParseNamedBlockClause();
        return new FunctionDeclarationSyntax(
            isTask ? SyntaxKind.TaskDeclaration : SyntaxKind.FunctionDeclaration,
            attributes, proto, semi, new SyntaxList<SyntaxNode>(items), end, endBlockName);
    }

    public FunctionPrototypeSyntax ParseFunctionPrototype()
    {
        var kw = Base.Consume();
        bool isFn = kw.Kind == TokenKind.FunctionKeyword;
        List<ClassSpecifierSyntax> specifiers = [];
        while (Base.PeekKind() == TokenKind.Colon)
            specifiers.Add(new ClassSpecifierSyntax(Base.Consume(), Base.Consume()));
        Token lifetime = SyntaxFacts.IsLifetimeModifier(Base.PeekKind()) ? Base.Consume() : Token.Empty;

        DataTypeSyntax returnType = isFn && !IsFunctionNameWithoutReturnType()
            ? ParseDataType(allowImplicit: true)
            : new ImplicitTypeSyntax(Token.Empty, SyntaxList<VariableDimensionSyntax>.Empty, Token.Empty);

        NameSyntax name = Base.PeekKind() == TokenKind.NewKeyword
            ? new KeywordNameSyntax(SyntaxKind.ConstructorName, Base.Consume())
            : ParseName(NameOptions.IsType);

        FunctionPortListSyntax? portList = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseFunctionPortList() : null;
        return new FunctionPrototypeSyntax(kw, new SyntaxList<ClassSpecifierSyntax>(specifiers), lifetime, returnType, name, portList);
    }

    private bool IsFunctionNameWithoutReturnType()
    {
        var k = Base.PeekKind();
        if (k == TokenKind.NewKeyword) return true;
        if (k == TokenKind.Identifier && ScanQualifiedName(0) is int after)
            return Base.PeekKindAt(after) is TokenKind.OpenParenthesis or TokenKind.Semicolon;
        return false;
    }

    public FunctionPortListSyntax ParseFunctionPortList()
    {
        var op = Base.Expect(TokenKind.OpenParenthesis);
        List<SyntaxElement<FunctionPortBaseSyntax>> ports = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            if (Base.PeekKind() == TokenKind.DefaultKeyword)
            {
                ports.Add(new DefaultFunctionPortSyntax(Base.Consume()));
            }
            else
            {
                var attrs = ParseAttributes();
                var constKw = Base.ConsumeIfOrEmpty(TokenKind.ConstKeyword);
                Token dir = SyntaxFacts.IsPortDirection(Base.PeekKind()) ? Base.Consume() : Token.Empty;
                var staticKw = Base.ConsumeIfOrEmpty(TokenKind.StaticKeyword);
                var varKw = Base.ConsumeIfOrEmpty(TokenKind.VarKeyword);
                var dt = ParsePortDataType();
                var decl = ParseDeclarator();
                ports.Add(new FunctionPortSyntax(attrs, constKw, dir, staticKw, varKw, dt, decl));
            }
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) ports.Add(comma);
            else break;
        }
        return new FunctionPortListSyntax(op, new SeparatedSyntaxList<FunctionPortBaseSyntax>(ports), Base.Expect(TokenKind.CloseParenthesis));
    }

    // --- Classes & Constraints ---

    private ClassDeclarationSyntax ParseClassDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        Token virtualOrInterface = Base.PeekKind() is TokenKind.VirtualKeyword or TokenKind.InterfaceKeyword ? Base.Consume() : Token.Empty;
        var classKw = Base.Expect(TokenKind.ClassKeyword);
        ClassSpecifierSyntax? finalSpec = Base.PeekKind() == TokenKind.Colon
            ? new ClassSpecifierSyntax(Base.Consume(), Base.Consume())
            : null;
        var name = Base.Expect(TokenKind.Identifier);
        Meta.ClassNames.Add(name.ValueText);

        ParameterPortListSyntax? parameters = Base.PeekKind() == TokenKind.Hash ? ParseParameterPortList() : null;

        ExtendsClauseSyntax? extendsClause = null;
        if (Base.PeekKind() == TokenKind.ExtendsKeyword)
        {
            var ekw = Base.Consume();
            var baseName = ParseName(NameOptions.IsType);
            ArgumentListSyntax? args = null;
            DefaultExtendsClauseArgSyntax? defaulted = null;
            if (Base.PeekKind() == TokenKind.OpenParenthesis)
            {
                if (Base.PeekKindAt(1) == TokenKind.DefaultKeyword && Base.PeekKindAt(2) == TokenKind.CloseParenthesis)
                    defaulted = new DefaultExtendsClauseArgSyntax(Base.Consume(), Base.Consume(), Base.Consume());
                else
                    args = ParseArgumentList();
            }
            extendsClause = new ExtendsClauseSyntax(ekw, baseName, args, defaulted);
        }

        ImplementsClauseSyntax? implementsClause = null;
        if (Base.PeekKind() == TokenKind.ImplementsKeyword)
        {
            var ikw = Base.Consume();
            List<SyntaxElement<NameSyntax>> ifaces = [];
            while (true)
            {
                ifaces.Add(ParseName(NameOptions.IsType));
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) ifaces.Add(comma);
                else break;
            }
            implementsClause = new ImplementsClauseSyntax(ikw, new SeparatedSyntaxList<NameSyntax>(ifaces));
        }

        var semi = Base.Expect(TokenKind.Semicolon);
        List<MemberSyntax> items = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndClassKeyword)
        {
            if (ParseClassItem() is MemberSyntax item)
                items.Add(item);
            else
            {
                Base.AddDiag(DiagCode.ExpectedMember, Base.Peek().Location);
                Base.SkipToken();
            }
        }
        var endClass = Base.Expect(TokenKind.EndClassKeyword);
        var endBlockName = ParseNamedBlockClause();
        return new ClassDeclarationSyntax(
            attributes, virtualOrInterface, classKw, finalSpec, name, parameters,
            extendsClause, implementsClause, semi, new SyntaxList<MemberSyntax>(items), endClass, endBlockName);
    }

    private MemberSyntax? ParseClassItem()
    {
        var attributes = ParseAttributes();
        if (Base.PeekKind() == TokenKind.EndClassKeyword || Base.IsAtEnd)
            return null;
        if (Base.PeekKind() == TokenKind.Semicolon)
            return new EmptyMemberSyntax(attributes, TokenList.Empty, Base.Consume());

        List<Token> quals = [];
        while (SyntaxFacts.IsMemberQualifier(Base.PeekKind()))
        {
            if (Base.PeekKind() == TokenKind.VirtualKeyword
                && Base.PeekKindAt(1) is not (TokenKind.FunctionKeyword or TokenKind.TaskKeyword
                    or TokenKind.ClassKeyword or TokenKind.PureKeyword or TokenKind.ExternKeyword
                    or TokenKind.LocalKeyword or TokenKind.ProtectedKeyword or TokenKind.StaticKeyword))
            {
                break;
            }
            quals.Add(Base.Consume());
        }

        var qualifiers = new TokenList(quals);
        bool isExternOrPure = quals.Any(static q => q.Kind is TokenKind.ExternKeyword or TokenKind.PureKeyword);

        return Base.PeekKind() switch
        {
            TokenKind.FunctionKeyword or TokenKind.TaskKeyword => isExternOrPure
                ? new ClassMethodPrototypeSyntax(attributes, qualifiers, ParseFunctionPrototype(), Base.Expect(TokenKind.Semicolon))
                : new ClassMethodDeclarationSyntax(attributes, qualifiers, ParseFunctionDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty)),
            TokenKind.ConstraintKeyword => ParseConstraintDeclaration(attributes, qualifiers),
            TokenKind.TypedefKeyword => ParseTypedefDeclaration(attributes),
            TokenKind.ParameterKeyword or TokenKind.LocalParamKeyword => ParseParameterDeclarationStatement(attributes),
            TokenKind.CoverGroupKeyword => ParseCovergroupDeclaration(attributes),
            TokenKind.ClassKeyword => ParseClassDeclaration(attributes),
            _ => new ClassPropertyDeclarationSyntax(attributes, qualifiers, ParseDataDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty)),
        };
    }

    public MemberSyntax ParseConstraintDeclaration(SyntaxList<AttributeInstanceSyntax> attributes, TokenList qualifiers)
    {
        var kw = Base.Expect(TokenKind.ConstraintKeyword);
        List<ClassSpecifierSyntax> specs = [];
        while (Base.PeekKind() == TokenKind.Colon)
            specs.Add(new ClassSpecifierSyntax(Base.Consume(), Base.Consume()));
        var name = ParseName();
        if (Base.PeekKind() == TokenKind.Semicolon)
            return new ConstraintPrototypeSyntax(attributes, qualifiers, kw, new SyntaxList<ClassSpecifierSyntax>(specs), name, Base.Consume());
        return new ConstraintDeclarationSyntax(attributes, qualifiers, kw, new SyntaxList<ClassSpecifierSyntax>(specs), name, ParseConstraintBlock());
    }

    public ConstraintBlockSyntax ParseConstraintBlock()
    {
        var ob = Base.Expect(TokenKind.OpenBrace);
        List<ConstraintItemSyntax> items = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseBrace)
            items.Add(ParseConstraintItem());
        return new ConstraintBlockSyntax(ob, new SyntaxList<ConstraintItemSyntax>(items), Base.Expect(TokenKind.CloseBrace));
    }

    private ConstraintItemSyntax ParseConstraintItem()
    {
        switch (Base.PeekKind())
        {
            case TokenKind.OpenBrace:
                return ParseConstraintBlock();
            case TokenKind.SolveKeyword:
                return new SolveBeforeConstraintSyntax(
                    Base.Consume(),
                    ParseExpressionList(TokenKind.BeforeKeyword),
                    Base.Expect(TokenKind.BeforeKeyword),
                    ParseExpressionList(TokenKind.Semicolon),
                    Base.Expect(TokenKind.Semicolon));
            case TokenKind.UniqueKeyword:
                return new UniquenessConstraintSyntax(Base.Consume(), ParseRangeList(), Base.Expect(TokenKind.Semicolon));
            case TokenKind.DisableKeyword:
                return new DisableConstraintSyntax(
                    Base.Consume(), Base.Expect(TokenKind.SoftKeyword), ParseExpression(), Base.Expect(TokenKind.Semicolon));
            case TokenKind.IfKeyword:
                var ifKw = Base.Consume();
                var op = Base.Expect(TokenKind.OpenParenthesis);
                var cond = ParseExpression();
                var cp = Base.Expect(TokenKind.CloseParenthesis);
                var cons = ParseConstraintItem();
                ElseConstraintClauseSyntax? elseClause = Base.PeekKind() == TokenKind.ElseKeyword
                    ? new ElseConstraintClauseSyntax(Base.Consume(), ParseConstraintItem())
                    : null;
                return new ConditionalConstraintSyntax(ifKw, op, cond, cp, cons, elseClause);
            case TokenKind.ForeachKeyword:
                return new LoopConstraintSyntax(Base.Consume(), ParseForeachLoopList(), ParseConstraintItem());
            default:
                var soft = Base.ConsumeIfOrEmpty(TokenKind.SoftKeyword);
                var expr = ParseExpression();
                if (soft.IsEmpty && Base.PeekKind() == TokenKind.MinusArrow)
                    return new ImplicationConstraintSyntax(expr, Base.Consume(), ParseConstraintItem());
                return new ExpressionConstraintSyntax(soft, expr, Base.Expect(TokenKind.Semicolon));
        }
    }

    // --- Modport, Clocking, Covergroup ---

    private ModportDeclarationSyntax ParseModportDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.ModPortKeyword);
        List<SyntaxElement<ModportItemSyntax>> items = [];
        while (true)
        {
            var name = Base.Expect(TokenKind.Identifier);
            var op = Base.Expect(TokenKind.OpenParenthesis);
            List<SyntaxElement<MemberSyntax>> ports = [];
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
            {
                var portAttrs = ParseAttributes();
                switch (Base.PeekKind())
                {
                    case TokenKind.ClockingKeyword:
                        ports.Add(new ModportClockingPortSyntax(portAttrs, Base.Consume(), Base.Expect(TokenKind.Identifier)));
                        break;
                    case TokenKind.ImportKeyword or TokenKind.ExportKeyword:
                        var ie = Base.Consume();
                        List<SyntaxElement<ModportPortSyntax>> subPorts = [];
                        while (true)
                        {
                            if (Base.PeekKind() is TokenKind.FunctionKeyword or TokenKind.TaskKeyword)
                                subPorts.Add(new ModportSubroutinePortSyntax(ParseFunctionPrototype()));
                            else
                                subPorts.Add(new ModportNamedPortSyntax(Base.Expect(TokenKind.Identifier)));
                            if (Base.PeekKind() == TokenKind.Comma && !SyntaxFacts.IsPossibleModportPort(Base.PeekKindAt(1)))
                                subPorts.Add(Base.Consume());
                            else break;
                        }
                        ports.Add(new ModportSubroutinePortListSyntax(portAttrs, ie, new SeparatedSyntaxList<ModportPortSyntax>(subPorts)));
                        break;
                    default:
                        var dir = Base.Consume();
                        List<SyntaxElement<ModportPortSyntax>> simplePorts = [];
                        while (true)
                        {
                            if (Base.PeekKind() == TokenKind.Dot)
                            {
                                var dot = Base.Consume();
                                var pname = Base.Expect(TokenKind.Identifier);
                                var op2 = Base.Expect(TokenKind.OpenParenthesis);
                                ExpressionSyntax? expr = Base.PeekKind() == TokenKind.CloseParenthesis ? null : ParseExpression();
                                var cp2 = Base.Expect(TokenKind.CloseParenthesis);
                                simplePorts.Add(new ModportExplicitPortSyntax(dot, pname, op2, expr, cp2));
                            }
                            else
                            {
                                simplePorts.Add(new ModportNamedPortSyntax(Base.Expect(TokenKind.Identifier)));
                            }
                            if (Base.PeekKind() == TokenKind.Comma && !SyntaxFacts.IsPossibleModportPort(Base.PeekKindAt(1)))
                                simplePorts.Add(Base.Consume());
                            else break;
                        }
                        ports.Add(new ModportSimplePortListSyntax(portAttrs, dir, new SeparatedSyntaxList<ModportPortSyntax>(simplePorts)));
                        break;
                }
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) ports.Add(comma);
                else break;
            }
            var cp = Base.Expect(TokenKind.CloseParenthesis);
            items.Add(new ModportItemSyntax(name, new AnsiPortListSyntax(op, new SeparatedSyntaxList<MemberSyntax>(ports), cp)));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma2) items.Add(comma2);
            else break;
        }
        return new ModportDeclarationSyntax(attributes, kw, new SeparatedSyntaxList<ModportItemSyntax>(items), Base.Expect(TokenKind.Semicolon));
    }

    private ClockingDeclarationSyntax ParseClockingDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        Token globalOrDefault = Base.PeekKind() is TokenKind.GlobalKeyword or TokenKind.DefaultKeyword ? Base.Consume() : Token.Empty;
        var clocking = Base.Expect(TokenKind.ClockingKeyword);
        var blockName = Base.ConsumeIfOrEmpty(TokenKind.Identifier);
        var at = Base.Expect(TokenKind.At);
        EventExpressionSyntax ev = Base.PeekKind() == TokenKind.OpenParenthesis
            ? new ParenthesizedEventExpressionSyntax(Base.Consume(), ParseEventExpression(), Base.Expect(TokenKind.CloseParenthesis))
            : ParseEventExpression();
        var semi = Base.Expect(TokenKind.Semicolon);
        List<MemberSyntax> items = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndClockingKeyword)
        {
            switch (Base.PeekKind())
            {
                case TokenKind.DefaultKeyword:
                    items.Add(new DefaultSkewItemSyntax(
                        SyntaxList<AttributeInstanceSyntax>.Empty, Base.Consume(), ParseClockingDirection(), Base.Expect(TokenKind.Semicolon)));
                    break;
                case TokenKind.InputKeyword or TokenKind.OutputKeyword or TokenKind.InOutKeyword:
                    var dir = ParseClockingDirection();
                    List<SyntaxElement<AttributeSpecSyntax>> decls = [];
                    while (true)
                    {
                        var name = Base.Expect(TokenKind.Identifier);
                        var val = Base.PeekKind() == TokenKind.Equals ? ParseEqualsValueClause() : null;
                        decls.Add(new AttributeSpecSyntax(name, val));
                        if (Base.ConsumeIf(TokenKind.Comma) is Token comma) decls.Add(comma);
                        else break;
                    }
                    items.Add(new ClockingItemSyntax(
                        SyntaxList<AttributeInstanceSyntax>.Empty, dir,
                        new SeparatedSyntaxList<AttributeSpecSyntax>(decls), Base.Expect(TokenKind.Semicolon)));
                    break;
                default:
                    if (ParseMember() is MemberSyntax m) items.Add(m);
                    else Base.SkipToken();
                    break;
            }
        }
        var endClocking = Base.Expect(TokenKind.EndClockingKeyword);
        var endBlockName = ParseNamedBlockClause();
        return new ClockingDeclarationSyntax(
            attributes, globalOrDefault, clocking, blockName, at, ev, semi,
            new SyntaxList<MemberSyntax>(items), endClocking, endBlockName);
    }

    private ClockingDirectionSyntax ParseClockingDirection()
    {
        if (Base.PeekKind() == TokenKind.InOutKeyword)
            return new ClockingDirectionSyntax(Base.Consume(), null, Token.Empty, null);
        Token input = Token.Empty, output = Token.Empty;
        ClockingSkewSyntax? inputSkew = null, outputSkew = null;
        if (Base.PeekKind() == TokenKind.InputKeyword)
        {
            input = Base.Consume();
            inputSkew = ParseClockingSkew();
        }
        if (Base.PeekKind() == TokenKind.OutputKeyword)
        {
            output = Base.Consume();
            outputSkew = ParseClockingSkew();
        }
        return new ClockingDirectionSyntax(input, inputSkew, output, outputSkew);
    }

    private ClockingSkewSyntax? ParseClockingSkew()
    {
        Token edge = Base.PeekKind() is TokenKind.PosEdgeKeyword or TokenKind.NegEdgeKeyword or TokenKind.EdgeKeyword
            ? Base.Consume()
            : Token.Empty;
        TimingControlSyntax? delay = Base.PeekKind() == TokenKind.Hash ? ParseTimingControl() : null;
        return edge.IsEmpty && delay is null ? null : new ClockingSkewSyntax(edge, delay);
    }

    private CovergroupDeclarationSyntax ParseCovergroupDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var cg = Base.Expect(TokenKind.CoverGroupKeyword);
        var extends = Base.ConsumeIfOrEmpty(TokenKind.ExtendsKeyword);
        var name = Base.Expect(TokenKind.Identifier);
        FunctionPortListSyntax? portList = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseFunctionPortList() : null;
        SyntaxNode? ev = null;
        if (Base.PeekKind() == TokenKind.At)
            ev = ParseEventControl();
        else if (Base.PeekKind() == TokenKind.WithKeyword)
        {
            var with = Base.Consume();
            var fn = Base.Expect(TokenKind.FunctionKeyword);
            var sample = Base.Expect(TokenKind.Identifier);
            FunctionPortListSyntax? pl = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseFunctionPortList() : null;
            ev = new WithFunctionSampleSyntax(with, fn, sample, pl);
        }
        var semi = Base.Expect(TokenKind.Semicolon);
        List<MemberSyntax> members = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndGroupKeyword)
        {
            var mAttrs = ParseAttributes();
            var label = ParseNamedLabel();
            members.Add(Base.PeekKind() switch
            {
                TokenKind.CoverPointKeyword => ParseCoverpoint(mAttrs, label),
                TokenKind.CrossKeyword => ParseCoverCross(mAttrs, label),
                _ => new CoverageOptionSyntax(mAttrs, ParseExpressionOrAssignment(), Base.Expect(TokenKind.Semicolon)),
            });
        }
        var endgroup = Base.Expect(TokenKind.EndGroupKeyword);
        var endBlockName = ParseNamedBlockClause();
        return new CovergroupDeclarationSyntax(
            attributes, cg, extends, name, portList, ev, semi,
            new SyntaxList<MemberSyntax>(members), endgroup, endBlockName);
    }

    private CoverpointSyntax ParseCoverpoint(SyntaxList<AttributeInstanceSyntax> attributes, NamedLabelSyntax? label)
    {
        var cp = Base.Expect(TokenKind.CoverPointKeyword);
        var expr = ParseExpression();
        var iff = ParseCoverageIffClause();
        Token ob = Token.Empty, cb = Token.Empty, emptySemi = Token.Empty;
        SyntaxList<MemberSyntax> members;
        if (Base.PeekKind() == TokenKind.OpenBrace)
        {
            ob = Base.Consume();
            List<MemberSyntax> ms = [];
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseBrace)
                ms.Add(ParseCoverageBinsOrOption());
            cb = Base.Expect(TokenKind.CloseBrace);
            members = new SyntaxList<MemberSyntax>(ms);
        }
        else
        {
            members = SyntaxList<MemberSyntax>.Empty;
            emptySemi = Base.Expect(TokenKind.Semicolon);
        }
        return new CoverpointSyntax(
            attributes,
            new ImplicitTypeSyntax(Token.Empty, SyntaxList<VariableDimensionSyntax>.Empty, Token.Empty),
            label, cp, expr, iff, ob, members, cb, emptySemi);
    }

    private CoverCrossSyntax ParseCoverCross(SyntaxList<AttributeInstanceSyntax> attributes, NamedLabelSyntax? label)
    {
        var cross = Base.Expect(TokenKind.CrossKeyword);
        List<SyntaxElement<NameSyntax>> items = [];
        while (true)
        {
            items.Add(ParseName());
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) items.Add(comma);
            else break;
        }
        var iff = ParseCoverageIffClause();
        Token ob = Token.Empty, cb = Token.Empty, emptySemi = Token.Empty;
        SyntaxList<MemberSyntax> members;
        if (Base.PeekKind() == TokenKind.OpenBrace)
        {
            ob = Base.Consume();
            List<MemberSyntax> ms = [];
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseBrace)
                ms.Add(ParseCoverageBinsOrOption());
            cb = Base.Expect(TokenKind.CloseBrace);
            members = new SyntaxList<MemberSyntax>(ms);
        }
        else
        {
            members = SyntaxList<MemberSyntax>.Empty;
            emptySemi = Base.Expect(TokenKind.Semicolon);
        }
        return new CoverCrossSyntax(attributes, label, cross, new SeparatedSyntaxList<NameSyntax>(items), iff, ob, members, cb, emptySemi);
    }

    private CoverageIffClauseSyntax? ParseCoverageIffClause() =>
        Base.PeekKind() == TokenKind.IffKeyword
            ? new CoverageIffClauseSyntax(
                Base.Consume(), Base.Expect(TokenKind.OpenParenthesis), ParseExpression(), Base.Expect(TokenKind.CloseParenthesis))
            : null;

    private MemberSyntax ParseCoverageBinsOrOption()
    {
        var attributes = ParseAttributes();
        var wildcard = Base.ConsumeIfOrEmpty(TokenKind.WildcardKeyword);
        if (Base.PeekKind() is TokenKind.BinsKeyword or TokenKind.IllegalBinsKeyword or TokenKind.IgnoreBinsKeyword)
        {
            var kw = Base.Consume();
            var name = Base.Expect(TokenKind.Identifier);
            CoverageBinsArraySizeSyntax? size = null;
            if (Base.PeekKind() == TokenKind.OpenBracket)
            {
                var ob = Base.Consume();
                ExpressionSyntax? e = Base.PeekKind() == TokenKind.CloseBracket ? null : ParseExpression();
                size = new CoverageBinsArraySizeSyntax(ob, e, Base.Expect(TokenKind.CloseBracket));
            }
            var eq = Base.Expect(TokenKind.Equals);
            CoverageBinInitializerSyntax init;
            if (Base.PeekKind() == TokenKind.DefaultKeyword)
            {
                init = new DefaultCoverageBinInitializerSyntax(Base.Consume(), Base.ConsumeIfOrEmpty(TokenKind.SequenceKeyword));
            }
            else if (Base.PeekKind() == TokenKind.OpenBrace)
            {
                var ranges = ParseRangeList();
                WithClauseSyntax? withClause = Base.PeekKind() == TokenKind.WithKeyword
                    ? new WithClauseSyntax(Base.Consume(), Base.Expect(TokenKind.OpenParenthesis), ParseExpression(), Base.Expect(TokenKind.CloseParenthesis))
                    : null;
                init = new RangeCoverageBinInitializerSyntax(ranges, withClause);
            }
            else
            {
                init = new ExpressionCoverageBinInitializerSyntax(ParseExpression());
            }
            return new CoverageBinsSyntax(attributes, wildcard, kw, name, size, eq, init, ParseCoverageIffClause(), Base.Expect(TokenKind.Semicolon));
        }
        return new CoverageOptionSyntax(attributes, ParseExpressionOrAssignment(), Base.Expect(TokenKind.Semicolon));
    }

    // --- Assertions, Properties, Sequences, Checkers, Let ---

    private MemberSyntax ParseAssertionMember(SyntaxList<AttributeInstanceSyntax> attributes, NamedLabelSyntax? label) =>
        ParseAssertionStatement(label, SyntaxList<AttributeInstanceSyntax>.Empty) switch
        {
            ConcurrentAssertionStatementSyntax c => new ConcurrentAssertionMemberSyntax(attributes, c),
            ImmediateAssertionStatementSyntax i => new ImmediateAssertionMemberSyntax(attributes, i),
            _ => new EmptyMemberSyntax(attributes, TokenList.Empty, Token.Missing(TokenKind.Semicolon, Base.Peek().Location)),
        };

    private AssertionItemPortListSyntax ParseAssertionItemPortList()
    {
        var op = Base.Expect(TokenKind.OpenParenthesis);
        List<SyntaxElement<AssertionItemPortSyntax>> ports = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            var attrs = ParseAttributes();
            var local = Base.ConsumeIfOrEmpty(TokenKind.LocalKeyword);
            Token dir = SyntaxFacts.IsPortDirection(Base.PeekKind()) ? Base.Consume() : Token.Empty;
            var dt = ParsePortDataType();
            var name = Base.Expect(TokenKind.Identifier);
            var dims = ParseVariableDimensions();
            EqualsAssertionArgClauseSyntax? defVal = Base.PeekKind() == TokenKind.Equals
                ? new EqualsAssertionArgClauseSyntax(Base.Consume(), ParsePropertyExpr())
                : null;
            ports.Add(new AssertionItemPortSyntax(attrs, local, dir, dt, name, dims, defVal));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) ports.Add(comma);
            else break;
        }
        return new AssertionItemPortListSyntax(op, new SeparatedSyntaxList<AssertionItemPortSyntax>(ports), Base.Expect(TokenKind.CloseParenthesis));
    }

    private PropertyDeclarationSyntax ParsePropertyDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.PropertyKeyword);
        var name = Base.Expect(TokenKind.Identifier);
        AssertionItemPortListSyntax? portList = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseAssertionItemPortList() : null;
        var semi = Base.Expect(TokenKind.Semicolon);
        var vars = ParseLocalVariableDeclarations();
        var spec = ParsePropertySpec();
        var optSemi = Base.ConsumeIfOrEmpty(TokenKind.Semicolon);
        var end = Base.Expect(TokenKind.EndPropertyKeyword);
        return new PropertyDeclarationSyntax(attributes, kw, name, portList, semi, vars, spec, optSemi, end, ParseNamedBlockClause());
    }

    private SequenceDeclarationSyntax ParseSequenceDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.SequenceKeyword);
        var name = Base.Expect(TokenKind.Identifier);
        AssertionItemPortListSyntax? portList = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseAssertionItemPortList() : null;
        var semi = Base.Expect(TokenKind.Semicolon);
        var vars = ParseLocalVariableDeclarations();
        var seqExpr = ParseSequenceExpr();
        var optSemi = Base.ConsumeIfOrEmpty(TokenKind.Semicolon);
        var end = Base.Expect(TokenKind.EndSequenceKeyword);
        return new SequenceDeclarationSyntax(attributes, kw, name, portList, semi, vars, seqExpr, optSemi, end, ParseNamedBlockClause());
    }

    private SyntaxList<LocalVariableDeclarationSyntax> ParseLocalVariableDeclarations()
    {
        List<LocalVariableDeclarationSyntax> vars = [];
        while (IsVariableDeclaration())
        {
            vars.Add(new LocalVariableDeclarationSyntax(
                SyntaxList<AttributeInstanceSyntax>.Empty,
                Base.ConsumeIfOrEmpty(TokenKind.VarKeyword),
                ParseDataType(allowImplicit: false),
                ParseDeclarators(),
                Base.Expect(TokenKind.Semicolon)));
        }
        return new SyntaxList<LocalVariableDeclarationSyntax>(vars);
    }

    private CheckerDeclarationSyntax ParseCheckerDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.CheckerKeyword);
        var name = Base.Expect(TokenKind.Identifier);
        AssertionItemPortListSyntax? portList = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseAssertionItemPortList() : null;
        var semi = Base.Expect(TokenKind.Semicolon);
        List<MemberSyntax> members = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndCheckerKeyword)
        {
            if (Base.PeekKind() == TokenKind.RandKeyword)
            {
                var rand = Base.Consume();
                members.Add(new CheckerDataDeclarationSyntax(
                    SyntaxList<AttributeInstanceSyntax>.Empty, rand,
                    ParseDataDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty)));
            }
            else if (ParseMember() is MemberSyntax m)
            {
                members.Add(m);
            }
            else
            {
                Base.SkipToken();
            }
        }
        var end = Base.Expect(TokenKind.EndCheckerKeyword);
        return new CheckerDeclarationSyntax(attributes, kw, name, portList, semi, new SyntaxList<MemberSyntax>(members), end, ParseNamedBlockClause());
    }

    public LetDeclarationSyntax ParseLetDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.LetKeyword);
        var id = Base.Expect(TokenKind.Identifier);
        AssertionItemPortListSyntax? portList = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseAssertionItemPortList() : null;
        return new LetDeclarationSyntax(attributes, kw, id, portList, Base.Expect(TokenKind.Equals), ParseExpression(), Base.Expect(TokenKind.Semicolon));
    }

    // --- Miscellaneous Members ---

    private DPIImportSyntax ParseDpiImport(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.ImportKeyword);
        var spec = Base.Expect(TokenKind.StringLiteral);
        Token prop = Base.PeekKind() is TokenKind.ContextKeyword or TokenKind.PureKeyword ? Base.Consume() : Token.Empty;
        Token cId = Token.Empty, eq = Token.Empty;
        if (Base.PeekKind() == TokenKind.Identifier && Base.PeekKindAt(1) == TokenKind.Equals)
        {
            cId = Base.Consume();
            eq = Base.Consume();
        }
        return new DPIImportSyntax(attributes, kw, spec, prop, cId, eq, ParseFunctionPrototype(), Base.Expect(TokenKind.Semicolon));
    }

    private DPIExportSyntax ParseDpiExport(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.ExportKeyword);
        var spec = Base.Expect(TokenKind.StringLiteral);
        Token cId = Token.Empty, eq = Token.Empty;
        if (Base.PeekKind() == TokenKind.Identifier && Base.PeekKindAt(1) == TokenKind.Equals)
        {
            cId = Base.Consume();
            eq = Base.Consume();
        }
        var fnOrTask = Base.PeekKind() is TokenKind.FunctionKeyword or TokenKind.TaskKeyword
            ? Base.Consume()
            : Base.Expect(TokenKind.FunctionKeyword);
        return new DPIExportSyntax(attributes, kw, spec, cId, eq, fnOrTask, Base.Expect(TokenKind.Identifier), Base.Expect(TokenKind.Semicolon));
    }

    private TimeUnitsDeclarationSyntax ParseTimeUnitsDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Consume();
        var time = Base.Expect(TokenKind.TimeLiteral);
        DividerClauseSyntax? div = Base.PeekKind() == TokenKind.Slash
            ? new DividerClauseSyntax(Base.Consume(), Base.Expect(TokenKind.TimeLiteral))
            : null;
        return new TimeUnitsDeclarationSyntax(attributes, kw, time, div, Base.Expect(TokenKind.Semicolon));
    }

    private DefParamSyntax ParseDefparam(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.DefParamKeyword);
        List<SyntaxElement<DefParamAssignmentSyntax>> assigns = [];
        while (true)
        {
            assigns.Add(new DefParamAssignmentSyntax(ParseName(), ParseEqualsValueClause()));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) assigns.Add(comma);
            else break;
        }
        return new DefParamSyntax(attributes, kw, new SeparatedSyntaxList<DefParamAssignmentSyntax>(assigns), Base.Expect(TokenKind.Semicolon));
    }

    private SpecparamDeclarationSyntax ParseSpecparamDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var kw = Base.Expect(TokenKind.SpecParamKeyword);
        var implicitType = new ImplicitTypeSyntax(Token.Empty, ParseVariableDimensions(), Token.Empty);
        List<SyntaxElement<SpecparamDeclaratorSyntax>> decls = [];
        while (true)
        {
            var name = Base.Expect(TokenKind.Identifier);
            var eq = Base.Expect(TokenKind.Equals);
            var val1 = ParseMinTypMaxExpression();
            decls.Add(new SpecparamDeclaratorSyntax(name, eq, Token.Empty, val1, Token.Empty, null, Token.Empty));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) decls.Add(comma);
            else break;
        }
        return new SpecparamDeclarationSyntax(attributes, kw, implicitType, new SeparatedSyntaxList<SpecparamDeclaratorSyntax>(decls), Base.Expect(TokenKind.Semicolon));
    }

    private BindDirectiveSyntax ParseBindDirective(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        Meta.HasBindDirectives = true;
        var bind = Base.Expect(TokenKind.BindKeyword);
        var target = ParseName();
        BindTargetListSyntax? targetInstances = null;
        if (Base.PeekKind() == TokenKind.Colon)
        {
            var colon = Base.Consume();
            List<SyntaxElement<NameSyntax>> targets = [];
            while (true)
            {
                targets.Add(ParseName());
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) targets.Add(comma);
                else break;
            }
            targetInstances = new BindTargetListSyntax(colon, new SeparatedSyntaxList<NameSyntax>(targets));
        }
        var inst = ParseHierarchyInstantiation(SyntaxList<AttributeInstanceSyntax>.Empty);
        return new BindDirectiveSyntax(attributes, bind, target, targetInstances, inst);
    }

    private SpecifyBlockSyntax ParseSpecifyBlock(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var specify = Base.Expect(TokenKind.SpecifyKeyword);
        List<MemberSyntax> items = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndSpecifyKeyword)
        {
            switch (Base.PeekKind())
            {
                case TokenKind.SpecParamKeyword:
                    items.Add(ParseSpecparamDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty));
                    break;
                case TokenKind.SystemIdentifier:
                    var name = Base.Consume();
                    var op = Base.Expect(TokenKind.OpenParenthesis);
                    List<SyntaxElement<TimingCheckArgSyntax>> args = [];
                    while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
                    {
                        if (Base.PeekKind() == TokenKind.Comma)
                        {
                            args.Add(new EmptyTimingCheckArgSyntax(Token.Empty));
                            args.Add(Base.Consume());
                            continue;
                        }
                        if (Base.PeekKind() is TokenKind.PosEdgeKeyword or TokenKind.NegEdgeKeyword or TokenKind.EdgeKeyword)
                        {
                            var edge = Base.Consume();
                            var terminal = ParseExpression();
                            TimingCheckEventConditionSyntax? cond = Base.PeekKind() == TokenKind.TripleAnd
                                ? new TimingCheckEventConditionSyntax(Base.Consume(), ParseExpression())
                                : null;
                            args.Add(new TimingCheckEventArgSyntax(edge, null, terminal, cond));
                        }
                        else
                        {
                            args.Add(new ExpressionTimingCheckArgSyntax(ParseExpression()));
                        }
                        if (Base.ConsumeIf(TokenKind.Comma) is Token comma) args.Add(comma);
                        else break;
                    }
                    items.Add(new SystemTimingCheckSyntax(
                        SyntaxList<AttributeInstanceSyntax>.Empty, name, op,
                        new SeparatedSyntaxList<TimingCheckArgSyntax>(args),
                        Base.Expect(TokenKind.CloseParenthesis), Base.Expect(TokenKind.Semicolon)));
                    break;
                case TokenKind.OpenParenthesis:
                    items.Add(ParsePathDeclaration());
                    break;
                default:
                    Base.SkipToken();
                    break;
            }
        }
        return new SpecifyBlockSyntax(attributes, specify, new SyntaxList<MemberSyntax>(items), Base.Expect(TokenKind.EndSpecifyKeyword));
    }

    private PathDeclarationSyntax ParsePathDeclaration()
    {
        var op = Base.Expect(TokenKind.OpenParenthesis);
        Token edgeId = Base.PeekKind() is TokenKind.PosEdgeKeyword or TokenKind.NegEdgeKeyword or TokenKind.EdgeKeyword
            ? Base.Consume()
            : Token.Empty;
        List<SyntaxElement<NameSyntax>> inputs = [];
        while (true)
        {
            inputs.Add(ParseName());
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) inputs.Add(comma);
            else break;
        }
        Token polarity = Base.PeekKind() is TokenKind.Plus or TokenKind.Minus ? Base.Consume() : Token.Empty;
        Token pathOp = Base.PeekKind() is TokenKind.EqualsArrow or TokenKind.StarArrow
            ? Base.Consume()
            : Base.Expect(TokenKind.EqualsArrow);
        List<SyntaxElement<NameSyntax>> outputs = [];
        while (true)
        {
            outputs.Add(ParseName());
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) outputs.Add(comma);
            else break;
        }
        var desc = new PathDescriptionSyntax(
            op, edgeId, new SeparatedSyntaxList<NameSyntax>(inputs), polarity, pathOp,
            new SimplePathSuffixSyntax(new SeparatedSyntaxList<NameSyntax>(outputs)),
            Base.Expect(TokenKind.CloseParenthesis));

        var eq = Base.Expect(TokenKind.Equals);
        Token dOpen = Token.Empty, dClose = Token.Empty;
        List<SyntaxElement<ExpressionSyntax>> delays = [];
        if (Base.PeekKind() == TokenKind.OpenParenthesis)
        {
            dOpen = Base.Consume();
            while (true)
            {
                delays.Add(ParseMinTypMaxExpression());
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) delays.Add(comma);
                else break;
            }
            dClose = Base.Expect(TokenKind.CloseParenthesis);
        }
        else
        {
            delays.Add(ParseMinTypMaxExpression());
        }
        return new PathDeclarationSyntax(
            SyntaxList<AttributeInstanceSyntax>.Empty, desc, eq, dOpen,
            new SeparatedSyntaxList<ExpressionSyntax>(delays), dClose, Base.Expect(TokenKind.Semicolon));
    }

    private UdpDeclarationSyntax ParseUdpDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var primitive = Base.Expect(TokenKind.PrimitiveKeyword);
        var name = Base.Expect(TokenKind.Identifier);
        var op = Base.Expect(TokenKind.OpenParenthesis);
        List<SyntaxElement<IdentifierNameSyntax>> ports = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            ports.Add(new IdentifierNameSyntax(Base.Expect(TokenKind.Identifier)));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) ports.Add(comma);
            else break;
        }
        var portList = new NonAnsiUdpPortListSyntax(
            op, new SeparatedSyntaxList<IdentifierNameSyntax>(ports),
            Base.Expect(TokenKind.CloseParenthesis), Base.Expect(TokenKind.Semicolon));

        List<SyntaxElement<UdpPortDeclSyntax>> portDecls = [];
        while (Base.PeekKind() is TokenKind.OutputKeyword or TokenKind.InputKeyword or TokenKind.RegKeyword)
        {
            var kw = Base.Consume();
            if (kw.Kind is TokenKind.OutputKeyword or TokenKind.RegKeyword)
            {
                var reg = Base.ConsumeIfOrEmpty(TokenKind.RegKeyword);
                var pname = Base.Expect(TokenKind.Identifier);
                var init = Base.PeekKind() == TokenKind.Equals ? ParseEqualsValueClause() : null;
                portDecls.Add(new UdpOutputPortDeclSyntax(SyntaxList<AttributeInstanceSyntax>.Empty, kw, reg, pname, init));
                portDecls.Add(Base.Expect(TokenKind.Semicolon));
            }
            else
            {
                List<SyntaxElement<IdentifierNameSyntax>> names = [];
                while (true)
                {
                    names.Add(new IdentifierNameSyntax(Base.Expect(TokenKind.Identifier)));
                    if (Base.ConsumeIf(TokenKind.Comma) is Token comma) names.Add(comma);
                    else break;
                }
                portDecls.Add(new UdpInputPortDeclSyntax(
                    SyntaxList<AttributeInstanceSyntax>.Empty, kw, new SeparatedSyntaxList<IdentifierNameSyntax>(names)));
                portDecls.Add(Base.Expect(TokenKind.Semicolon));
            }
        }

        UdpInitialStmtSyntax? initialStmt = Base.PeekKind() == TokenKind.InitialKeyword
            ? new UdpInitialStmtSyntax(Base.Consume(), Base.Expect(TokenKind.Identifier), Base.Expect(TokenKind.Equals), ParseExpression(), Base.Expect(TokenKind.Semicolon))
            : null;

        var table = Base.Expect(TokenKind.TableKeyword);
        List<UdpEntrySyntax> entries = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndTableKeyword)
        {
            List<UdpFieldBaseSyntax> inputs = [];
            while (!Base.IsAtEnd && Base.PeekKind() is not (TokenKind.Colon or TokenKind.Semicolon or TokenKind.EndTableKeyword))
                inputs.Add(ParseUdpField());
            var colon1 = Base.Expect(TokenKind.Colon);
            UdpFieldBaseSyntax? field1 = Base.PeekKind() is not (TokenKind.Colon or TokenKind.Semicolon or TokenKind.EndTableKeyword)
                ? ParseUdpField()
                : null;
            UdpFieldBaseSyntax? current, nextField;
            Token colon2;
            if (Base.PeekKind() == TokenKind.Colon)
            {
                colon2 = Base.Consume();
                current = field1;
                nextField = ParseUdpField();
            }
            else
            {
                colon2 = Token.Empty;
                current = null;
                nextField = field1;
            }
            entries.Add(new UdpEntrySyntax(
                new SyntaxList<UdpFieldBaseSyntax>(inputs), colon1, current, colon2, nextField, Base.Expect(TokenKind.Semicolon)));
        }
        var endtable = Base.Expect(TokenKind.EndTableKeyword);
        var body = new UdpBodySyntax(
            new SeparatedSyntaxList<UdpPortDeclSyntax>(portDecls), initialStmt, table,
            new SyntaxList<UdpEntrySyntax>(entries), endtable);
        var endPrim = Base.Expect(TokenKind.EndPrimitiveKeyword);
        return new UdpDeclarationSyntax(attributes, primitive, name, portList, body, endPrim, ParseNamedBlockClause());
    }

    private UdpFieldBaseSyntax ParseUdpField()
    {
        if (Base.PeekKind() == TokenKind.OpenParenthesis)
        {
            var op = Base.Consume();
            var first = Base.Consume();
            Token second = Base.PeekKind() != TokenKind.CloseParenthesis ? Base.Consume() : Token.Empty;
            return new UdpEdgeFieldSyntax(op, first, second, Base.Expect(TokenKind.CloseParenthesis));
        }
        return new UdpSimpleFieldSyntax(Base.Consume());
    }

    private ConfigDeclarationSyntax ParseConfigDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        Meta.HasConfigBlocks = true;
        var config = Base.Expect(TokenKind.ConfigKeyword);
        var name = Base.Expect(TokenKind.Identifier);
        var semi1 = Base.Expect(TokenKind.Semicolon);
        List<ParameterDeclarationStatementSyntax> localparams = [];
        while (Base.PeekKind() == TokenKind.LocalParamKeyword)
            localparams.Add(ParseParameterDeclarationStatement(SyntaxList<AttributeInstanceSyntax>.Empty));
        var design = Base.Expect(TokenKind.DesignKeyword);
        List<ConfigCellIdentifierSyntax> topCells = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.Semicolon)
            topCells.Add(ParseConfigCellId());
        var semi2 = Base.Expect(TokenKind.Semicolon);
        List<ConfigRuleSyntax> rules = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndConfigKeyword)
        {
            switch (Base.PeekKind())
            {
                case TokenKind.DefaultKeyword:
                    rules.Add(new DefaultConfigRuleSyntax(Base.Consume(), ParseConfigLiblist(), Base.Expect(TokenKind.Semicolon)));
                    break;
                case TokenKind.CellKeyword:
                    rules.Add(new CellConfigRuleSyntax(Base.Consume(), ParseConfigCellId(), ParseConfigRuleClause(), Base.Expect(TokenKind.Semicolon)));
                    break;
                case TokenKind.InstanceKeyword:
                    var inst = Base.Consume();
                    var topMod = Base.Expect(TokenKind.Identifier);
                    List<ConfigInstanceIdentifierSyntax> instNames = [];
                    while (Base.PeekKind() == TokenKind.Dot)
                        instNames.Add(new ConfigInstanceIdentifierSyntax(Base.Consume(), Base.Expect(TokenKind.Identifier)));
                    rules.Add(new InstanceConfigRuleSyntax(
                        inst, topMod, new SyntaxList<ConfigInstanceIdentifierSyntax>(instNames),
                        ParseConfigRuleClause(), Base.Expect(TokenKind.Semicolon)));
                    break;
                default:
                    Base.SkipToken();
                    break;
            }
        }
        var endConfig = Base.Expect(TokenKind.EndConfigKeyword);
        return new ConfigDeclarationSyntax(
            attributes, config, name, semi1,
            new SyntaxList<ParameterDeclarationStatementSyntax>(localparams),
            design, new SyntaxList<ConfigCellIdentifierSyntax>(topCells), semi2,
            new SyntaxList<ConfigRuleSyntax>(rules), endConfig, ParseNamedBlockClause());
    }

    private ConfigCellIdentifierSyntax ParseConfigCellId()
    {
        var first = Base.Expect(TokenKind.Identifier);
        return Base.PeekKind() == TokenKind.Dot
            ? new ConfigCellIdentifierSyntax(first, Base.Consume(), Base.Expect(TokenKind.Identifier))
            : new ConfigCellIdentifierSyntax(Token.Empty, Token.Empty, first);
    }

    private ConfigLiblistSyntax ParseConfigLiblist()
    {
        var kw = Base.Expect(TokenKind.LibListKeyword);
        List<Token> libs = [];
        while (Base.PeekKind() == TokenKind.Identifier)
            libs.Add(Base.Consume());
        return new ConfigLiblistSyntax(kw, new TokenList(libs));
    }

    private ConfigRuleClauseSyntax ParseConfigRuleClause()
    {
        if (Base.PeekKind() == TokenKind.UseKeyword)
        {
            var useKw = Base.Consume();
            ConfigCellIdentifierSyntax? name = Base.PeekKind() == TokenKind.Identifier ? ParseConfigCellId() : null;
            ParameterValueAssignmentSyntax? paramAssigns = Base.PeekKind() == TokenKind.Hash ? ParseParameterValueAssignment() : null;
            Token colon = Token.Empty, config = Token.Empty;
            if (Base.PeekKind() == TokenKind.Colon)
            {
                colon = Base.Consume();
                config = Base.Expect(TokenKind.ConfigKeyword);
            }
            return new ConfigUseClauseSyntax(useKw, name, paramAssigns, colon, config);
        }
        return ParseConfigLiblist();
    }

    private MemberSyntax ParseExternMember(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var extKw = Base.Expect(TokenKind.ExternKeyword);
        var actualAttrs = ParseAttributes();
        return Base.PeekKind() switch
        {
            TokenKind.ModuleKeyword or TokenKind.MacromoduleKeyword or TokenKind.InterfaceKeyword or TokenKind.ProgramKeyword =>
                new ExternModuleDeclSyntax(attributes, extKw, actualAttrs, ParseModuleHeader()),
            TokenKind.ForkJoinKeyword or TokenKind.FunctionKeyword or TokenKind.TaskKeyword =>
                new ExternInterfaceMethodSyntax(
                    attributes, extKw, Base.ConsumeIfOrEmpty(TokenKind.ForkJoinKeyword),
                    ParseFunctionPrototype(), Base.Expect(TokenKind.Semicolon)),
            _ => new EmptyMemberSyntax(attributes, new TokenList([extKw]), Base.Expect(TokenKind.Semicolon)),
        };
    }

    private ElabSystemTaskSyntax ParseElabSystemTask(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var name = Base.Expect(TokenKind.SystemIdentifier);
        ArgumentListSyntax? args = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseArgumentList() : null;
        return new ElabSystemTaskSyntax(attributes, name, args, Base.Expect(TokenKind.Semicolon));
    }
}
