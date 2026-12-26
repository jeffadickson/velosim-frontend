using Vfe.Diagnostics;
using Vfe.Syntax;

namespace Vfe.Parsing;

public sealed partial class Parser
{
    public MemberSyntax? ParseMember()
    {
        if (!Base.EnterRecursion()) return null;
        var attributes = ParseAttributes();
        var result = ParseMemberInner(attributes);
        if (result is null && !attributes.IsEmpty)
        {
            Base.AddDiag(DiagCode.ExpectedMember, Base.Peek().Location);
            result = new EmptyMemberSyntax(attributes, TokenList.Empty, Token.Missing(TokenKind.Semicolon, Base.Peek().Location));
        }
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

            case TokenKind.Identifier when Base.PeekKindAt(1) == TokenKind.Colon
                && Base.PeekKindAt(2) is TokenKind.BeginKeyword or TokenKind.AssertKeyword
                    or TokenKind.AssumeKeyword or TokenKind.CoverKeyword or TokenKind.RestrictKeyword or TokenKind.ExpectKeyword:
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
                if (IsScopedCheckerInstantiation(0))
                    return ParseCheckerInstantiation(attributes);
                if (kind == TokenKind.Identifier)
                {
                    if (Base.PeekKindAt(1) == TokenKind.OpenParenthesis)
                    {
                        if ((SyntaxFacts.IsDriveStrength(Base.PeekKindAt(2)) && Base.PeekKindAt(3) == TokenKind.Comma) ||
                            (ScanBalancedParens(1) is int afterP && Base.PeekKindAt(afterP) is TokenKind.Semicolon or TokenKind.Comma))
                        {
                            return ParsePrimitiveInstantiation(attributes);
                        }
                    }
                    else if (Base.PeekKindAt(1) == TokenKind.Hash)
                    {
                        int dIdx = Base.PeekKindAt(2) == TokenKind.OpenParenthesis
                            ? (ScanBalancedParens(2) ?? -1)
                            : (Base.PeekKindAt(2) is TokenKind.IntegerLiteral or TokenKind.RealLiteral
                                or TokenKind.TimeLiteral or TokenKind.Identifier ? 3 : -1);
                        if (dIdx > 0 && Base.PeekKindAt(dIdx) == TokenKind.OpenParenthesis)
                            return ParsePrimitiveInstantiation(attributes);
                    }
                }
                if (kind == TokenKind.Identifier
                    && Base.PeekKindAt(1) == TokenKind.Dot
                    && Base.PeekKindAt(2) == TokenKind.Identifier
                    && Base.PeekKindAt(3) == TokenKind.Identifier)
                {
                    return ParsePortDeclaration(attributes);
                }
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
        bool inCellDefine = Base.PeekInCellDefine();
        var startKw = Base.PeekKind();
        var declKind = SyntaxFacts.GetModuleDeclarationKind(startKw);
        var endKind = SyntaxFacts.GetModuleEndKind(startKw);

        var header = ParseModuleHeader();
        if (declKind == SyntaxKind.PackageDeclaration)
            Meta.PackageNames.Add(header.Name.ValueText);
        else
        {
            Meta.ModuleNames.Add(header.Name.ValueText);
            if (declKind is SyntaxKind.ModuleDeclaration or SyntaxKind.ProgramDeclaration && inCellDefine)
                Meta.CellDefineModules.Add(header.Name.ValueText);
        }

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
        bool inTypeParam = false;
        if (Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
            {
                decls.Add(ParseParameterDeclaration(inPortList: true, ref inTypeParam));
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
        while (!Base.IsAtEnd)
        {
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

            if ((IsIdentKind(k, idx) || k == TokenKind.UnitSystemName) && ScanQualifiedName(idx) is int afterQ)
            {
                var next = Base.PeekKindAt(afterQ);
                if (next == TokenKind.Dot
                    && IsIdentKind(Base.PeekKindAt(afterQ + 1), afterQ + 1)
                    && IsIdentKind(Base.PeekKindAt(afterQ + 2), afterQ + 2))
                    return true;
                if (IsIdentKind(next, afterQ))
                    return true;
            }

            int depth = 0;
            bool nextItem = false;
            while (!Base.IsAtEnd)
            {
                var pk = Base.PeekKindAt(idx++);
                if (pk == TokenKind.EndOfFile) return false;
                if (pk is TokenKind.OpenParenthesis or TokenKind.OpenBracket or TokenKind.OpenBrace) depth++;
                else if (pk is TokenKind.CloseParenthesis or TokenKind.CloseBracket or TokenKind.CloseBrace)
                {
                    if (depth == 0) return false;
                    depth--;
                }
                else if (pk == TokenKind.Comma && depth == 0)
                {
                    nextItem = true;
                    break;
                }
            }
            if (!nextItem) return false;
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
        _ = isAnsi;
        var k = Base.PeekKind();
        if (k == TokenKind.InterfaceKeyword)
            return new InterfacePortHeaderSyntax(Base.Consume(), ParseDotMemberClause());
        if (k == TokenKind.Identifier && Base.PeekKindAt(1) == TokenKind.Dot && Base.PeekKindAt(2) == TokenKind.Identifier)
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
        var name = ExpectIdent();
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

    public ParameterDeclarationStatementSyntax ParseParameterDeclarationStatement(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        bool inTypeParam = false;
        return new ParameterDeclarationStatementSyntax(attributes, ParseParameterDeclaration(inPortList: false, ref inTypeParam), Base.Expect(TokenKind.Semicolon));
    }

    private ParameterDeclarationBaseSyntax ParseParameterDeclaration(bool inPortList, ref bool inTypeParam)
    {
        Token kw = Base.PeekKind() is TokenKind.ParameterKeyword or TokenKind.LocalParamKeyword ? Base.Consume() : Token.Empty;
        if (!kw.IsEmpty)
            inTypeParam = false;

        bool explicitTypeKw = Base.PeekKind() == TokenKind.TypeKeyword && Base.PeekKindAt(1) != TokenKind.OpenParenthesis;
        bool inheritedType = false;
        if (!explicitTypeKw && inPortList && inTypeParam)
        {
            var k = Base.PeekKind();
            // Check if this starts an explicit value-parameter data type (switches out of type mode)
            bool startsValueType =
                SyntaxFacts.GetIntegerType(k) != SyntaxKind.Unknown
                || SyntaxFacts.GetKeywordType(k) != SyntaxKind.Unknown
                || k is TokenKind.SignedKeyword or TokenKind.UnsignedKeyword
                    or TokenKind.OpenBracket or TokenKind.StructKeyword
                    or TokenKind.UnionKeyword or TokenKind.EnumKeyword
                    or TokenKind.VirtualKeyword or TokenKind.TypeKeyword;
            if (!startsValueType && k is TokenKind.Identifier or TokenKind.UnitSystemName)
            {
                if (ScanQualifiedName(0) is int after && Base.PeekKindAt(ScanDimensions(after)) == TokenKind.Identifier)
                    startsValueType = true;
            }
            if (startsValueType)
                inTypeParam = false;
            else
                inheritedType = true;
        }

        if (explicitTypeKw || inheritedType)
        {
            inTypeParam = true;
            var typeKw = explicitTypeKw ? Base.Consume() : Token.Empty;
            var restriction = explicitTypeKw ? ParseForwardTypeRestriction() : null;
            List<SyntaxElement<TypeAssignmentSyntax>> decls = [];
            while (true)
            {
                var name = Base.Expect(TokenKind.Identifier);
                EqualsTypeClauseSyntax? assign = null;
                if (Base.PeekKind() == TokenKind.Equals)
                {
                    var eq = Base.Consume();
                    // Use the same indexed interface path as an interface typedef.
                    bool dotted = Base.PeekKind() == TokenKind.Identifier &&
                        Base.PeekKindAt(ScanDimensions(1)) == TokenKind.Dot;
                    assign = new EqualsTypeClauseSyntax(eq, dotted
                        ? new NamedTypeSyntax(ParseName(NameOptions.None))
                        : ParseDataType(allowImplicit: false));
                }
                decls.Add(new TypeAssignmentSyntax(name, assign));
                if (!inPortList && Base.PeekKind() == TokenKind.Comma) decls.Add(Base.Consume());
                else break;
            }
            return new TypeParameterDeclarationSyntax(kw, typeKw, restriction, new SeparatedSyntaxList<TypeAssignmentSyntax>(decls));
        }

        var dt = ParsePortDataType();
        var declarators = inPortList
            ? new SeparatedSyntaxList<DeclaratorSyntax>([ParseDeclarator(allowMinTypMax: true)])
            : ParseDeclarators(allowMinTypMax: true);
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
        DataTypeSyntax? dt = null;
        if (Base.PeekKind() == TokenKind.Identifier)
        {
            int afterDims = ScanDimensions(1);
            if (Base.PeekKindAt(afterDims) == TokenKind.Dot)
            {
                // IEEE 1800 §6.18 interface-based typedef: `typedef iface_port[idx].type_id name;`
                dt = new NamedTypeSyntax(ParseName(NameOptions.None));
            }
        }
        dt ??= ParseDataType(allowImplicit: false);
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
            long before = Base.ConsumedCount;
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
            if (Base.ConsumedCount == before) Base.SkipToken();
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
        ParameterValueAssignmentSyntax? parameters = null;
        if (Base.PeekKind() == TokenKind.Hash)
        {
            if (Base.PeekKindAt(1) == TokenKind.OpenParenthesis)
            {
                parameters = ParseParameterValueAssignment();
            }
            else
            {
                var hash = Base.Consume();
                var val = ParseDelayValue();
                var ord = new OrderedParamAssignmentSyntax(val);
                parameters = new ParameterValueAssignmentSyntax(
                    hash, Token.Empty, new SeparatedSyntaxList<ParamAssignmentSyntax>([ord]), Token.Empty);
            }
        }
        var instances = ParseHierarchicalInstances();
        return new HierarchyInstantiationSyntax(attributes, type, parameters, instances, Base.Expect(TokenKind.Semicolon));
    }

    private CheckerInstantiationSyntax ParseCheckerInstantiation(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var type = ParseName(NameOptions.IsType);
        ParameterValueAssignmentSyntax? parameters = Base.PeekKind() == TokenKind.Hash ? ParseParameterValueAssignment() : null;
        var instances = ParseHierarchicalInstances();
        return new CheckerInstantiationSyntax(attributes, type, parameters, instances, Base.Expect(TokenKind.Semicolon));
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
            if (SyntaxFacts.IsPortDirection(Base.PeekKind())
                || (Base.PeekKind() == TokenKind.ConstKeyword && Base.PeekKindAt(1) == TokenKind.RefKeyword))
                items.Add(ParsePortDeclaration(SyntaxList<AttributeInstanceSyntax>.Empty));
            else
            {
                var chunk = ParseBlockItems(k => k == endKind || SyntaxFacts.IsPortDirection(k));
                items.AddRange(chunk.Items);
                if (!Base.IsAtEnd && Base.PeekKind() != endKind
                    && !SyntaxFacts.IsPortDirection(Base.PeekKind())
                    && !(Base.PeekKind() == TokenKind.ConstKeyword && Base.PeekKindAt(1) == TokenKind.RefKeyword))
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
            : ParseName(NameOptions.None);

        FunctionPortListSyntax? portList = Base.PeekKind() == TokenKind.OpenParenthesis ? ParseFunctionPortList() : null;
        return new FunctionPrototypeSyntax(kw, new SyntaxList<ClassSpecifierSyntax>(specifiers), lifetime, returnType, name, portList);
    }

    private bool IsFunctionNameWithoutReturnType()
    {
        var k = Base.PeekKind();
        if (k == TokenKind.NewKeyword) return true;
        if (k == TokenKind.Identifier)
        {
            // Walk qualified name allowing trailing `::new` or `.method` (interface extern method)
            int idx = 1;
            while (true)
            {
                if (Base.PeekKindAt(idx) == TokenKind.Hash && Base.PeekKindAt(idx + 1) == TokenKind.OpenParenthesis)
                {
                    int? after = ScanBalancedParens(idx + 1);
                    if (after is null) return false;
                    idx = after.Value;
                }
                if (Base.PeekKindAt(idx) == TokenKind.DoubleColon)
                {
                    idx++;
                    var nk = Base.PeekKindAt(idx);
                    if (nk == TokenKind.NewKeyword)
                    {
                        var nextAfterNew = Base.PeekKindAt(idx + 1);
                        return nextAfterNew is TokenKind.OpenParenthesis or TokenKind.Semicolon;
                    }
                    if (nk != TokenKind.Identifier) return false;
                    idx++;
                }
                else if (Base.PeekKindAt(idx) == TokenKind.Dot && Base.PeekKindAt(idx + 1) == TokenKind.Identifier)
                {
                    idx += 2;
                    break;
                }
                else
                {
                    break;
                }
            }
            return Base.PeekKindAt(idx) is TokenKind.OpenParenthesis or TokenKind.Semicolon;
        }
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
                DeclaratorSyntax decl;
                var pk = Base.PeekKind();
                if ((dt.Kind != SyntaxKind.ImplicitType || !dir.IsEmpty || !varKw.IsEmpty || !constKw.IsEmpty)
                    && pk is TokenKind.Comma or TokenKind.CloseParenthesis or TokenKind.Equals or TokenKind.OpenBracket)
                {
                    // IEEE 1800 §8.20 / §13.5 / §35.5.4: unnamed formal argument in prototype/DPI/modport
                    var dims = ParseVariableDimensions();
                    EqualsValueClauseSyntax? init = Base.PeekKind() == TokenKind.Equals ? ParseEqualsValueClause() : null;
                    decl = new DeclaratorSyntax(Token.Empty, dims, init);
                }
                else
                {
                    decl = ParseDeclarator();
                }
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
        ClassSpecifierSyntax? finalSpec = null;
        if (Base.PeekKind() == TokenKind.Colon)
        {
            finalSpec = new ClassSpecifierSyntax(Base.Consume(), Base.Consume());
        }
        else if (Base.PeekKind() is TokenKind.StaticKeyword or TokenKind.AutomaticKeyword)
        {
            // IEEE 1800-2017 §8.3 optional class lifetime
            finalSpec = new ClassSpecifierSyntax(Token.Empty, Base.Consume());
        }
        var name = Base.Expect(TokenKind.Identifier);
        Meta.ClassNames.Add(name.ValueText);

        ParameterPortListSyntax? parameters = Base.PeekKind() == TokenKind.Hash ? ParseParameterPortList() : null;

        ExtendsClauseSyntax? extendsClause = null;
        ImplementsClauseSyntax? implementsClause = null;
        if (virtualOrInterface.Kind == TokenKind.InterfaceKeyword && Base.PeekKind() == TokenKind.ExtendsKeyword)
        {
            // IEEE 1800 §8.26: interface class may extend multiple interface classes
            var ekw = Base.Consume();
            List<SyntaxElement<NameSyntax>> bases = [];
            while (true)
            {
                bases.Add(ParseName(NameOptions.IsType));
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) bases.Add(comma);
                else break;
            }
            implementsClause = new ImplementsClauseSyntax(ekw, new SeparatedSyntaxList<NameSyntax>(bases));
        }
        else if (Base.PeekKind() == TokenKind.ExtendsKeyword)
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

        if (implementsClause is null && Base.PeekKind() == TokenKind.ImplementsKeyword)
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
            var before = Base.Peek().Location;
            if (ParseClassItem() is MemberSyntax item)
                items.Add(item);
            else
            {
                Base.AddDiag(DiagCode.ExpectedMember, Base.Peek().Location);
                Base.SkipToken();
            }
            if (Base.Peek().Location == before)
                Base.SkipToken();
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

        // Handle `virtual class` / `interface class` nested class declarations (IEEE 1800-2023 §8.26)
        if (Base.PeekKind() is TokenKind.InterfaceKeyword or TokenKind.VirtualKeyword
            && Base.PeekKindAt(1) == TokenKind.ClassKeyword)
        {
            return ParseClassDeclaration(attributes);
        }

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
            TokenKind.InterfaceKeyword when Base.PeekKindAt(1) == TokenKind.ClassKeyword => ParseClassDeclaration(attributes),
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
        {
            long before = Base.ConsumedCount;
            items.Add(ParseConstraintItem());
            // Recovery may synthesize both expression and semicolon.
            if (Base.ConsumedCount == before) Base.SkipToken();
        }
        return new ConstraintBlockSyntax(ob, new SyntaxList<ConstraintItemSyntax>(items), Base.Expect(TokenKind.CloseBrace));
    }

    private ConstraintItemSyntax ParseConstraintItem()
    {
        if (!Base.EnterRecursion())
            return new ExpressionConstraintSyntax(Token.Empty, MissingExpression(), Token.Missing(TokenKind.Semicolon, Base.Peek().Location));
        var item = ParseConstraintItemCore();
        Base.LeaveRecursion();
        return item;
    }

    private ConstraintItemSyntax ParseConstraintItemCore()
    {
        // A concatenation closes before its statement terminator.
        if (Base.PeekKind() == TokenKind.OpenBrace)
        {
            int depth = 1;
            for (int i = 1; depth > 0; ++i)
            {
                var kind = Base.PeekKindAt(i);
                if (kind is TokenKind.EndOfFile or TokenKind.Semicolon ||
                    (i == 1 && kind == TokenKind.CloseBrace)) return ParseConstraintBlock();
                if (kind == TokenKind.OpenBrace) ++depth;
                if (kind == TokenKind.CloseBrace) --depth;
            }
        }
        switch (Base.PeekKind())
        {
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
                var expr = ParseSubExpression(new ExprOptions(InConstraint: soft.IsEmpty), 0);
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
        else if (Base.PeekKind() == TokenKind.DoubleAt)
        {
            // IEEE 1800 §19.3: `@@(begin foo or end bar)` block event expression
            var da = Base.Consume();
            var op = Base.Expect(TokenKind.OpenParenthesis);
            BlockEventExpressionSyntax ParsePrimaryBlockEv()
            {
                Token bkw = Base.PeekKind() is TokenKind.BeginKeyword or TokenKind.EndKeyword
                    ? Base.Consume()
                    : Base.Expect(TokenKind.BeginKeyword);
                return new PrimaryBlockEventExpressionSyntax(bkw, ParseName());
            }
            BlockEventExpressionSyntax be = ParsePrimaryBlockEv();
            while (Base.PeekKind() == TokenKind.OrKeyword)
            {
                var okw = Base.Consume();
                be = new BinaryBlockEventExpressionSyntax(be, okw, ParsePrimaryBlockEv());
            }
            var cp = Base.Expect(TokenKind.CloseParenthesis);
            ev = new BlockCoverageEventSyntax(da, op, be, cp);
        }
        var semi = Base.Expect(TokenKind.Semicolon);
        List<MemberSyntax> members = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndGroupKeyword)
        {
            var before = Base.Peek().Location;
            var mAttrs = ParseAttributes();
            if (Base.PeekKind() == TokenKind.Semicolon)
            {
                members.Add(new EmptyMemberSyntax(mAttrs, TokenList.Empty, Base.Consume()));
                continue;
            }
            if (Base.PeekKind() is TokenKind.FunctionKeyword or TokenKind.TaskKeyword)
            {
                members.Add(ParseFunctionDeclaration(mAttrs));
                continue;
            }
            if (Base.PeekKind() == TokenKind.TypedefKeyword)
            {
                members.Add(ParseTypedefDeclaration(mAttrs));
                continue;
            }
            // Check for typed coverpoint: `<data_type> <label>: coverpoint <expr>`
            bool hasCpType = false;
            if (Base.PeekKind() is not (TokenKind.CoverPointKeyword or TokenKind.CrossKeyword)
                && !(Base.PeekKind() == TokenKind.Identifier && Base.PeekKindAt(1) == TokenKind.Colon))
            {
                if (SyntaxFacts.IsPossibleDataType(Base.PeekKind()) && Base.PeekKind() != TokenKind.Identifier)
                    hasCpType = true;
                else if (Base.PeekKind() == TokenKind.Identifier
                    && Base.PeekKindAt(1) == TokenKind.Identifier
                    && Base.PeekKindAt(2) == TokenKind.Colon)
                    hasCpType = true;
            }
            if (hasCpType)
            {
                var dt = ParseDataType(allowImplicit: false);
                var cpLabel = ParseNamedLabel();
                if (Base.PeekKind() == TokenKind.CoverPointKeyword)
                    members.Add(ParseCoverpoint(mAttrs, dt, cpLabel));
                else
                    members.Add(new CoverageOptionSyntax(mAttrs, ParseExpressionOrAssignment(), Base.Expect(TokenKind.Semicolon)));
                if (Base.Peek().Location == before) Base.SkipToken();
                continue;
            }
            var label = ParseNamedLabel();
            members.Add(Base.PeekKind() switch
            {
                TokenKind.CoverPointKeyword => ParseCoverpoint(mAttrs, null, label),
                TokenKind.CrossKeyword => ParseCoverCross(mAttrs, label),
                _ => new CoverageOptionSyntax(mAttrs, ParseExpressionOrAssignment(), Base.Expect(TokenKind.Semicolon)),
            });
            if (Base.Peek().Location == before) Base.SkipToken();
        }
        var endgroup = Base.Expect(TokenKind.EndGroupKeyword);
        var endBlockName = ParseNamedBlockClause();
        return new CovergroupDeclarationSyntax(
            attributes, cg, extends, name, portList, ev, semi,
            new SyntaxList<MemberSyntax>(members), endgroup, endBlockName);
    }

    private CoverpointSyntax ParseCoverpoint(SyntaxList<AttributeInstanceSyntax> attributes, DataTypeSyntax? dt, NamedLabelSyntax? label)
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
            {
                var before = Base.Peek().Location;
                ms.Add(ParseCoverageBinsOrOption(inCross: false));
                if (Base.Peek().Location == before) Base.SkipToken();
            }
            cb = Base.Expect(TokenKind.CloseBrace);
            members = new SyntaxList<MemberSyntax>(ms);
        }
        else
        {
            members = SyntaxList<MemberSyntax>.Empty;
            emptySemi = Base.Expect(TokenKind.Semicolon);
        }
        dt ??= new ImplicitTypeSyntax(Token.Empty, SyntaxList<VariableDimensionSyntax>.Empty, Token.Empty);
        return new CoverpointSyntax(
            attributes, dt, label, cp, expr, iff, ob, members, cb, emptySemi);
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
            {
                var before = Base.Peek().Location;
                ms.Add(ParseCoverageBinsOrOption(inCross: true));
                if (Base.Peek().Location == before) Base.SkipToken();
            }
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

    private TransListCoverageBinInitializerSyntax ParseTransList()
    {
        bool IsTransRepeatStart() =>
            Base.PeekKind() == TokenKind.OpenBracket
            && Base.PeekKindAt(1) is TokenKind.Star or TokenKind.MinusArrow or TokenKind.Equals;

        List<SyntaxElement<TransSetSyntax>> sets = [];
        while (Base.PeekKind() == TokenKind.OpenParenthesis)
        {
            var op = Base.Consume();
            List<SyntaxElement<TransRangeSyntax>> ranges = [];
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
            {
                List<SyntaxElement<ExpressionSyntax>> items = [];
                while (!Base.IsAtEnd
                    && Base.PeekKind() is not (TokenKind.CloseParenthesis or TokenKind.EqualsArrow)
                    && !IsTransRepeatStart())
                {
                    items.Add(ParseValueRangeElement());
                    if (Base.ConsumeIf(TokenKind.Comma) is Token comma) items.Add(comma);
                    else break;
                }
                TransRepeatRangeSyntax? rep = null;
                if (IsTransRepeatStart())
                {
                    var ob = Base.Consume();
                    var spec = Base.Consume(); // *, ->, =
                    SelectorSyntax? sel = Base.PeekKind() == TokenKind.CloseBracket ? null : ParseSelector();
                    var cb = Base.Expect(TokenKind.CloseBracket);
                    rep = new TransRepeatRangeSyntax(ob, spec, sel, cb);
                }
                ranges.Add(new TransRangeSyntax(new SeparatedSyntaxList<ExpressionSyntax>(items), rep));
                if (Base.ConsumeIf(TokenKind.EqualsArrow) is Token arr) ranges.Add(arr);
                else break;
            }
            var cp = Base.Expect(TokenKind.CloseParenthesis);
            sets.Add(new TransSetSyntax(op, new SeparatedSyntaxList<TransRangeSyntax>(ranges), cp));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma2) sets.Add(comma2);
            else break;
        }
        return new TransListCoverageBinInitializerSyntax(new SeparatedSyntaxList<TransSetSyntax>(sets));
    }

    private BinsSelectExpressionSyntax ParseBinsSelectExpr()
    {
        if (!Base.EnterRecursion())
            return new SimpleBinsSelectExprSyntax(MissingExpression(), null);
        int outerTree = Base.BeginTree();
        var left = ParseBinsSelectPrimary();
        while (Base.PeekKind() is TokenKind.DoubleAnd or TokenKind.DoubleOr)
        {
            var op = Base.Consume();
            var right = ParseBinsSelectPrimary();
            left = Base.GrowTree() ? new BinaryBinsSelectExprSyntax(left, op, right) : right;
        }
        Base.EndTree(outerTree);
        Base.LeaveRecursion();
        return left;
    }

    private BinsSelectConditionExprSyntax ParseBinsSelectCondition()
    {
        var bo = Base.Expect(TokenKind.BinsOfKeyword);
        var op = Base.Expect(TokenKind.OpenParenthesis);
        var nm = ParseName();
        var cp = Base.Expect(TokenKind.CloseParenthesis);
        IntersectClauseSyntax? ic = null;
        if (Base.PeekKind() == TokenKind.IntersectKeyword)
        {
            var ikw = Base.Consume();
            var rl = ParseRangeList(bins: true);
            ic = new IntersectClauseSyntax(ikw, rl);
        }
        return new BinsSelectConditionExprSyntax(bo, op, nm, cp, ic);
    }

    private BinsSelectExpressionSyntax ParseBinsSelectPrimary()
    {
        BinsSelectExpressionSyntax expr;
        if (Base.PeekKind() == TokenKind.Exclamation && Base.PeekKindAt(1) == TokenKind.BinsOfKeyword)
        {
            var bang = Base.Consume();
            var cond = ParseBinsSelectCondition();
            expr = new UnaryBinsSelectExprSyntax(bang, cond);
        }
        else if (Base.PeekKind() == TokenKind.Exclamation && Base.PeekKindAt(1) == TokenKind.OpenParenthesis)
        {
            var bang = Base.Consume();
            var op = Base.Consume();
            // Attach `!` as skipped trivia on `(` to preserve lossless CST roundtrip
            var tr = new Trivia[op.TriviaList.Length + 1];
            tr[0] = Trivia.FromSkippedTokens([bang]);
            Array.Copy(op.TriviaList, 0, tr, 1, op.TriviaList.Length);
            op = op.WithTrivia(tr);
            var inner = ParseBinsSelectExpr();
            var cp = Base.Expect(TokenKind.CloseParenthesis);
            expr = new ParenthesizedBinsSelectExprSyntax(op, inner, cp);
        }
        else if (Base.PeekKind() == TokenKind.BinsOfKeyword)
        {
            expr = ParseBinsSelectCondition();
        }
        else if (Base.PeekKind() == TokenKind.OpenParenthesis)
        {
            var op = Base.Consume();
            var inner = ParseBinsSelectExpr();
            var cp = Base.Expect(TokenKind.CloseParenthesis);
            expr = new ParenthesizedBinsSelectExprSyntax(op, inner, cp);
        }
        else
        {
            var e = ParseSubExpression(default, 4);
            var mc = ParseMatchesClause();
            expr = new SimpleBinsSelectExprSyntax(e, mc);
        }
        if (Base.PeekKind() == TokenKind.WithKeyword)
        {
            var wkw = Base.Consume();
            var op = Base.Expect(TokenKind.OpenParenthesis);
            var filter = ParseExpression();
            var cp = Base.Expect(TokenKind.CloseParenthesis);
            var mc = ParseMatchesClause();
            expr = new BinSelectWithFilterExprSyntax(expr, wkw, op, filter, cp, mc);
        }
        return expr;
    }

    private MemberSyntax ParseCoverageBinsOrOption(bool inCross = false)
    {
        var attributes = ParseAttributes();
        if (Base.PeekKind() == TokenKind.Semicolon)
            return new EmptyMemberSyntax(attributes, TokenList.Empty, Base.Consume());
        if (Base.PeekKind() is TokenKind.FunctionKeyword or TokenKind.TaskKeyword)
            return ParseFunctionDeclaration(attributes);
        if (Base.PeekKind() == TokenKind.TypedefKeyword)
            return ParseTypedefDeclaration(attributes);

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
            if (inCross && wildcard.IsEmpty && size is null && Base.PeekKind() != TokenKind.DefaultKeyword)
            {
                var sel = ParseBinsSelectExpr();
                var iff = ParseCoverageIffClause();
                var semi = Base.Expect(TokenKind.Semicolon);
                return new BinsSelectionSyntax(attributes, kw, name, eq, sel, iff, semi);
            }
            CoverageBinInitializerSyntax init;
            if (Base.PeekKind() == TokenKind.DefaultKeyword)
            {
                init = new DefaultCoverageBinInitializerSyntax(Base.Consume(), Base.ConsumeIfOrEmpty(TokenKind.SequenceKeyword));
            }
            else if (Base.PeekKind() == TokenKind.OpenBrace)
            {
                var ranges = ParseRangeList(bins: true);
                WithClauseSyntax? withClause = Base.PeekKind() == TokenKind.WithKeyword
                    ? new WithClauseSyntax(Base.Consume(), Base.Expect(TokenKind.OpenParenthesis), ParseExpression(), Base.Expect(TokenKind.CloseParenthesis))
                    : null;
                init = new RangeCoverageBinInitializerSyntax(ranges, withClause);
            }
            else if (Base.PeekKind() == TokenKind.OpenParenthesis)
            {
                init = ParseTransList();
            }
            else if (Base.PeekKind() == TokenKind.Identifier && Base.PeekKindAt(1) == TokenKind.WithKeyword)
            {
                var id = Base.Consume();
                var withKw = Base.Consume();
                var op = Base.Expect(TokenKind.OpenParenthesis);
                var expr = ParseExpression();
                var cp = Base.Expect(TokenKind.CloseParenthesis);
                init = new IdWithExprCoverageBinInitializerSyntax(id, new WithClauseSyntax(withKw, op, expr, cp));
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
            var varKw = Base.ConsumeIfOrEmpty(TokenKind.VarKeyword);
            var dt = ParsePortDataType();
            var name = ExpectIdent();
            var dims = ParseVariableDimensions();
            EqualsAssertionArgClauseSyntax? defVal = Base.PeekKind() == TokenKind.Equals
                ? new EqualsAssertionArgClauseSyntax(Base.Consume(), ParsePropertyExpr())
                : null;
            ports.Add(new AssertionItemPortSyntax(attrs, local, dir, varKw, dt, name, dims, defVal));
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
            assigns.Add(new DefParamAssignmentSyntax(ParseName(), ParseEqualsValueClause(allowMinTypMax: true)));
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
            Token op = Token.Empty, commaVal = Token.Empty, cp = Token.Empty;
            ExpressionSyntax val1;
            ExpressionSyntax? val2 = null;
            if (Base.PeekKind() == TokenKind.OpenParenthesis)
            {
                // Check for `(reject, error)` PATHPULSE$ tuple vs parenthesized expression
                op = Base.Consume();
                val1 = ParseMinTypMaxExpression();
                if (Base.ConsumeIf(TokenKind.Comma) is Token c)
                {
                    commaVal = c;
                    val2 = ParseMinTypMaxExpression();
                }
                cp = Base.Expect(TokenKind.CloseParenthesis);
            }
            else
            {
                val1 = ParseMinTypMaxExpression();
            }
            decls.Add(new SpecparamDeclaratorSyntax(name, eq, op, val1, commaVal, val2, cp));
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
        MemberSyntax inst = IsScopedCheckerInstantiation(0)
            ? ParseCheckerInstantiation(SyntaxList<AttributeInstanceSyntax>.Empty)
            : ParseHierarchyInstantiation(SyntaxList<AttributeInstanceSyntax>.Empty);
        return new BindDirectiveSyntax(attributes, bind, target, targetInstances, inst);
    }

    private SpecifyBlockSyntax ParseSpecifyBlock(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var specify = Base.Expect(TokenKind.SpecifyKeyword);
        List<MemberSyntax> items = [];
        var emptyAttrs = SyntaxList<AttributeInstanceSyntax>.Empty;
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.EndSpecifyKeyword)
        {
            var before = Base.Peek().Location;
            switch (Base.PeekKind())
            {
                case TokenKind.SpecParamKeyword:
                    items.Add(ParseSpecparamDeclaration(emptyAttrs));
                    break;
                case TokenKind.PulseStyleOnEventKeyword or TokenKind.PulseStyleOnDetectKeyword
                    or TokenKind.ShowCancelledKeyword or TokenKind.NoShowCancelledKeyword:
                {
                    var kw = Base.Consume();
                    List<SyntaxElement<NameSyntax>> inputs = [];
                    while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.Semicolon)
                    {
                        inputs.Add(ParseName());
                        if (Base.ConsumeIf(TokenKind.Comma) is Token comma) inputs.Add(comma);
                        else break;
                    }
                    items.Add(new PulseStyleDeclarationSyntax(emptyAttrs, kw, new SeparatedSyntaxList<NameSyntax>(inputs), Base.Expect(TokenKind.Semicolon)));
                    break;
                }
                case TokenKind.IfKeyword:
                {
                    var ifKw = Base.Consume();
                    var op = Base.Expect(TokenKind.OpenParenthesis);
                    var pred = ParseExpression();
                    var cp = Base.Expect(TokenKind.CloseParenthesis);
                    var path = ParsePathDeclaration();
                    items.Add(new ConditionalPathDeclarationSyntax(emptyAttrs, ifKw, op, pred, cp, path));
                    break;
                }
                case TokenKind.IfNoneKeyword:
                {
                    var kw = Base.Consume();
                    var path = ParsePathDeclaration();
                    items.Add(new IfNonePathDeclarationSyntax(emptyAttrs, kw, path));
                    break;
                }
                case TokenKind.SystemIdentifier:
                    var name = Base.Consume();
                    var opT = Base.Expect(TokenKind.OpenParenthesis);
                    List<SyntaxElement<TimingCheckArgSyntax>> args = [];
                    while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
                    {
                        if (Base.PeekKind() == TokenKind.Comma)
                        {
                            args.Add(new EmptyTimingCheckArgSyntax(Token.Empty));
                            args.Add(Base.Consume());
                            continue;
                        }
                        var ak = Base.PeekKind();
                        if (ak is TokenKind.PosEdgeKeyword or TokenKind.NegEdgeKeyword or TokenKind.EdgeKeyword)
                        {
                            var edge = Base.Consume();
                            EdgeControlSpecifierSyntax? edgeSpec = null;
                            if (ak == TokenKind.EdgeKeyword && Base.PeekKind() == TokenKind.OpenBracket)
                            {
                                var ob = Base.Consume();
                                List<SyntaxElement<EdgeDescriptorSyntax>> descs = [];
                                while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseBracket)
                                {
                                    var t1 = Base.Consume();
                                    Token t2 = Base.PeekKind() is not (TokenKind.Comma or TokenKind.CloseBracket) && !Base.IsAtEnd
                                        ? Base.Consume()
                                        : Token.Empty;
                                    descs.Add(new EdgeDescriptorSyntax(t1, t2));
                                    if (Base.ConsumeIf(TokenKind.Comma) is Token c) descs.Add(c);
                                    else break;
                                }
                                edgeSpec = new EdgeControlSpecifierSyntax(ob, new SeparatedSyntaxList<EdgeDescriptorSyntax>(descs), Base.Expect(TokenKind.CloseBracket));
                            }
                            var terminal = ParseSubExpression(default, 4);
                            TimingCheckEventConditionSyntax? cond = Base.PeekKind() == TokenKind.TripleAnd
                                ? new TimingCheckEventConditionSyntax(Base.Consume(), ParseExpression())
                                : null;
                            args.Add(new TimingCheckEventArgSyntax(edge, edgeSpec, terminal, cond));
                        }
                        else
                        {
                            var expr = ParseSubExpression(default, 4);
                            if (Base.PeekKind() == TokenKind.Colon)
                            {
                                var c1 = Base.Consume();
                                var typ = ParseExpression();
                                var c2 = Base.Expect(TokenKind.Colon);
                                var max = ParseExpression();
                                expr = new MinTypMaxExpressionSyntax(expr, c1, typ, c2, max);
                            }
                            else if (Base.PeekKind() == TokenKind.Question)
                            {
                                var pred = new ConditionalPredicateSyntax(new SeparatedSyntaxList<ConditionalPatternSyntax>([new ConditionalPatternSyntax(expr, null)]));
                                var q = Base.Consume();
                                var attrs = ParseAttributes();
                                var trueExpr = ParseSubExpression(default, 0);
                                var colon = Base.Expect(TokenKind.Colon);
                                var falseExpr = ParseSubExpression(default, 3);
                                expr = new ConditionalExpressionSyntax(pred, q, attrs, trueExpr, colon, falseExpr);
                            }
                            if (Base.PeekKind() == TokenKind.TripleAnd)
                            {
                                var cond = new TimingCheckEventConditionSyntax(Base.Consume(), ParseExpression());
                                args.Add(new TimingCheckEventArgSyntax(Token.Empty, null, expr, cond));
                            }
                            else
                            {
                                args.Add(new ExpressionTimingCheckArgSyntax(expr));
                            }
                        }
                        if (Base.ConsumeIf(TokenKind.Comma) is Token comma) args.Add(comma);
                        else break;
                    }
                    items.Add(new SystemTimingCheckSyntax(
                        emptyAttrs, name, opT,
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
            if (Base.Peek().Location == before)
                Base.SkipToken();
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

        PathSuffixSyntax suffix;
        if (Base.PeekKind() == TokenKind.OpenParenthesis)
        {
            // IEEE 1800 §30.4.3 edge-sensitive path suffix: `(output_list [+|-] : data_source_expr)`
            var sop = Base.Consume();
            List<SyntaxElement<NameSyntax>> outputs = [];
            while (!Base.IsAtEnd
                && Base.PeekKind() is not (TokenKind.CloseParenthesis or TokenKind.Colon
                    or TokenKind.PlusColon or TokenKind.MinusColon or TokenKind.Plus or TokenKind.Minus))
            {
                outputs.Add(ParseName());
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) outputs.Add(comma);
                else break;
            }
            Token sPol = Token.Empty, sCol;
            if (Base.PeekKind() is TokenKind.PlusColon or TokenKind.MinusColon)
            {
                sCol = Base.Consume();
            }
            else
            {
                if (Base.PeekKind() is TokenKind.Plus or TokenKind.Minus)
                    sPol = Base.Consume();
                sCol = Base.Expect(TokenKind.Colon);
            }
            var dataExpr = ParseExpression();
            var scp = Base.Expect(TokenKind.CloseParenthesis);
            suffix = new EdgeSensitivePathSuffixSyntax(sop, new SeparatedSyntaxList<NameSyntax>(outputs), sPol, sCol, dataExpr, scp);
        }
        else
        {
            List<SyntaxElement<NameSyntax>> outputs = [];
            while (true)
            {
                outputs.Add(ParseName());
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) outputs.Add(comma);
                else break;
            }
            suffix = new SimplePathSuffixSyntax(new SeparatedSyntaxList<NameSyntax>(outputs));
        }

        var desc = new PathDescriptionSyntax(
            op, edgeId, new SeparatedSyntaxList<NameSyntax>(inputs), polarity, pathOp,
            suffix, Base.Expect(TokenKind.CloseParenthesis));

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
            while (true)
            {
                delays.Add(ParseMinTypMaxExpression());
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) delays.Add(comma);
                else break;
            }
        }
        return new PathDeclarationSyntax(
            SyntaxList<AttributeInstanceSyntax>.Empty, desc, eq, dOpen,
            new SeparatedSyntaxList<ExpressionSyntax>(delays), dClose, Base.Expect(TokenKind.Semicolon));
    }

    private UdpPortListSyntax ParseUdpPortList()
    {
        var op = Base.Expect(TokenKind.OpenParenthesis);
        if (Base.PeekKind() == TokenKind.Dot
            && Base.PeekKindAt(1) == TokenKind.Star
            && Base.PeekKindAt(2) == TokenKind.CloseParenthesis)
        {
            var dot = Base.Consume();
            var star = Base.Consume();
            var cp = Base.Consume();
            return new WildcardUdpPortListSyntax(op, dot, star, cp, Base.Expect(TokenKind.Semicolon));
        }

        // Detect ANSI UDP port list: optional `(* ... *)` attributes followed by `output`/`input`/`reg`
        int idx = 0;
        while (Base.PeekKindAt(idx) == TokenKind.OpenParenthesis && Base.PeekKindAt(idx + 1) == TokenKind.Star)
        {
            if (ScanBalancedParens(idx) is not int after) break;
            idx = after;
        }
        if (Base.PeekKindAt(idx) is TokenKind.OutputKeyword or TokenKind.InputKeyword or TokenKind.RegKeyword)
        {
            List<SyntaxElement<UdpPortDeclSyntax>> ansiPorts = [];
            while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
            {
                var pattrs = ParseAttributes();
                var pk = Base.PeekKind();
                if (pk is TokenKind.OutputKeyword or TokenKind.RegKeyword)
                {
                    var kw = Base.Consume();
                    var reg = kw.Kind == TokenKind.OutputKeyword ? Base.ConsumeIfOrEmpty(TokenKind.RegKeyword) : Token.Empty;
                    var pname = Base.Expect(TokenKind.Identifier);
                    var init = Base.PeekKind() == TokenKind.Equals ? ParseEqualsValueClause() : null;
                    ansiPorts.Add(new UdpOutputPortDeclSyntax(pattrs, kw, reg, pname, init));
                }
                else
                {
                    var kw = Base.Expect(TokenKind.InputKeyword);
                    List<SyntaxElement<IdentifierNameSyntax>> names = [];
                    while (true)
                    {
                        names.Add(new IdentifierNameSyntax(Base.Expect(TokenKind.Identifier)));
                        if (Base.PeekKind() == TokenKind.Comma)
                        {
                            var nk = Base.PeekKindAt(1);
                            if (nk is TokenKind.InputKeyword or TokenKind.OutputKeyword or TokenKind.RegKeyword
                                || (nk == TokenKind.OpenParenthesis && Base.PeekKindAt(2) == TokenKind.Star))
                                break;
                            names.Add(Base.Consume());
                        }
                        else break;
                    }
                    ansiPorts.Add(new UdpInputPortDeclSyntax(pattrs, kw, new SeparatedSyntaxList<IdentifierNameSyntax>(names)));
                }
                if (Base.ConsumeIf(TokenKind.Comma) is Token comma) ansiPorts.Add(comma);
                else break;
            }
            return new AnsiUdpPortListSyntax(op, new SeparatedSyntaxList<UdpPortDeclSyntax>(ansiPorts), Base.Expect(TokenKind.CloseParenthesis), Base.Expect(TokenKind.Semicolon));
        }

        List<SyntaxElement<IdentifierNameSyntax>> ports = [];
        while (!Base.IsAtEnd && Base.PeekKind() != TokenKind.CloseParenthesis)
        {
            ports.Add(new IdentifierNameSyntax(Base.Expect(TokenKind.Identifier)));
            if (Base.ConsumeIf(TokenKind.Comma) is Token comma) ports.Add(comma);
            else break;
        }
        return new NonAnsiUdpPortListSyntax(
            op, new SeparatedSyntaxList<IdentifierNameSyntax>(ports),
            Base.Expect(TokenKind.CloseParenthesis), Base.Expect(TokenKind.Semicolon));
    }

    private UdpDeclarationSyntax ParseUdpDeclaration(SyntaxList<AttributeInstanceSyntax> attributes)
    {
        var primitive = Base.Expect(TokenKind.PrimitiveKeyword);
        var name = Base.Expect(TokenKind.Identifier);
        var portList = ParseUdpPortList();

        List<SyntaxElement<UdpPortDeclSyntax>> portDecls = [];
        while (!Base.IsAtEnd)
        {
            int idx = 0;
            while (Base.PeekKindAt(idx) == TokenKind.OpenParenthesis && Base.PeekKindAt(idx + 1) == TokenKind.Star)
            {
                if (ScanBalancedParens(idx) is not int after) break;
                idx = after;
            }
            if (Base.PeekKindAt(idx) is not (TokenKind.OutputKeyword or TokenKind.InputKeyword or TokenKind.RegKeyword))
                break;
            var pattrs = ParseAttributes();
            var kw = Base.Consume();
            if (kw.Kind is TokenKind.OutputKeyword or TokenKind.RegKeyword)
            {
                var reg = kw.Kind == TokenKind.OutputKeyword ? Base.ConsumeIfOrEmpty(TokenKind.RegKeyword) : Token.Empty;
                var pname = Base.Expect(TokenKind.Identifier);
                var init = Base.PeekKind() == TokenKind.Equals ? ParseEqualsValueClause() : null;
                portDecls.Add(new UdpOutputPortDeclSyntax(pattrs, kw, reg, pname, init));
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
                    pattrs, kw, new SeparatedSyntaxList<IdentifierNameSyntax>(names)));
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
        {
            long before = Base.ConsumedCount;
            topCells.Add(ParseConfigCellId());
            // Expect does not consume a token of the wrong kind, so step over it.
            if (Base.ConsumedCount == before) Base.SkipToken();
        }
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
            TokenKind.PrimitiveKeyword =>
                new ExternUdpDeclSyntax(attributes, extKw, actualAttrs, Base.Consume(), Base.Expect(TokenKind.Identifier), ParseUdpPortList()),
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
