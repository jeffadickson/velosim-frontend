using Slang.Parsing;

namespace Slang.Syntax;

/// <summary>Syntax-level predicates, operator precedence, associativity, and token-to-SyntaxKind mappings.</summary>
public static class SyntaxFacts
{
    public static SyntaxKind GetUnaryPrefixExpression(TokenKind kind) => kind switch
    {
        TokenKind.Plus => SyntaxKind.UnaryPlusExpression,
        TokenKind.Minus => SyntaxKind.UnaryMinusExpression,
        TokenKind.And => SyntaxKind.UnaryBitwiseAndExpression,
        TokenKind.TildeAnd => SyntaxKind.UnaryBitwiseNandExpression,
        TokenKind.Or => SyntaxKind.UnaryBitwiseOrExpression,
        TokenKind.TildeOr => SyntaxKind.UnaryBitwiseNorExpression,
        TokenKind.Xor => SyntaxKind.UnaryBitwiseXorExpression,
        TokenKind.XorTilde or TokenKind.TildeXor => SyntaxKind.UnaryBitwiseXnorExpression,
        TokenKind.DoublePlus => SyntaxKind.UnaryPreincrementExpression,
        TokenKind.DoubleMinus => SyntaxKind.UnaryPredecrementExpression,
        TokenKind.Tilde => SyntaxKind.UnaryBitwiseNotExpression,
        TokenKind.Exclamation => SyntaxKind.UnaryLogicalNotExpression,
        _ => SyntaxKind.Unknown,
    };

    public static SyntaxKind GetUnaryPostfixExpression(TokenKind kind) => kind switch
    {
        TokenKind.DoublePlus => SyntaxKind.PostincrementExpression,
        TokenKind.DoubleMinus => SyntaxKind.PostdecrementExpression,
        _ => SyntaxKind.Unknown,
    };

    public static SyntaxKind GetLiteralExpression(TokenKind kind) => kind switch
    {
        TokenKind.StringLiteral => SyntaxKind.StringLiteralExpression,
        TokenKind.IntegerLiteral => SyntaxKind.IntegerLiteralExpression,
        TokenKind.UnbasedUnsizedLiteral => SyntaxKind.UnbasedUnsizedLiteralExpression,
        TokenKind.RealLiteral => SyntaxKind.RealLiteralExpression,
        TokenKind.TimeLiteral => SyntaxKind.TimeLiteralExpression,
        TokenKind.NullKeyword => SyntaxKind.NullLiteralExpression,
        TokenKind.Dollar => SyntaxKind.WildcardLiteralExpression,
        _ => SyntaxKind.Unknown,
    };

    public static SyntaxKind GetBinaryExpression(TokenKind kind) => kind switch
    {
        TokenKind.Plus => SyntaxKind.AddExpression,
        TokenKind.Minus => SyntaxKind.SubtractExpression,
        TokenKind.Star => SyntaxKind.MultiplyExpression,
        TokenKind.Slash => SyntaxKind.DivideExpression,
        TokenKind.Percent => SyntaxKind.ModExpression,
        TokenKind.DoubleStar => SyntaxKind.PowerExpression,
        TokenKind.DoubleEquals => SyntaxKind.EqualityExpression,
        TokenKind.ExclamationEquals => SyntaxKind.InequalityExpression,
        TokenKind.TripleEquals => SyntaxKind.CaseEqualityExpression,
        TokenKind.ExclamationDoubleEquals => SyntaxKind.CaseInequalityExpression,
        TokenKind.DoubleEqualsQuestion => SyntaxKind.WildcardEqualityExpression,
        TokenKind.ExclamationEqualsQuestion => SyntaxKind.WildcardInequalityExpression,
        TokenKind.DoubleAnd => SyntaxKind.LogicalAndExpression,
        TokenKind.DoubleOr => SyntaxKind.LogicalOrExpression,
        TokenKind.MinusArrow => SyntaxKind.LogicalImplicationExpression,
        TokenKind.LessThanMinusArrow => SyntaxKind.LogicalEquivalenceExpression,
        TokenKind.LessThan => SyntaxKind.LessThanExpression,
        TokenKind.LessThanEquals => SyntaxKind.LessThanEqualExpression,
        TokenKind.GreaterThan => SyntaxKind.GreaterThanExpression,
        TokenKind.GreaterThanEquals => SyntaxKind.GreaterThanEqualExpression,
        TokenKind.And => SyntaxKind.BinaryAndExpression,
        TokenKind.Or => SyntaxKind.BinaryOrExpression,
        TokenKind.Xor => SyntaxKind.BinaryXorExpression,
        TokenKind.XorTilde or TokenKind.TildeXor => SyntaxKind.BinaryXnorExpression,
        TokenKind.RightShift => SyntaxKind.LogicalShiftRightExpression,
        TokenKind.TripleRightShift => SyntaxKind.ArithmeticShiftRightExpression,
        TokenKind.LeftShift => SyntaxKind.LogicalShiftLeftExpression,
        TokenKind.TripleLeftShift => SyntaxKind.ArithmeticShiftLeftExpression,
        TokenKind.InsideKeyword => SyntaxKind.InsideExpression,
        TokenKind.Equals => SyntaxKind.AssignmentExpression,
        TokenKind.PlusEqual => SyntaxKind.AddAssignmentExpression,
        TokenKind.MinusEqual => SyntaxKind.SubtractAssignmentExpression,
        TokenKind.StarEqual => SyntaxKind.MultiplyAssignmentExpression,
        TokenKind.SlashEqual => SyntaxKind.DivideAssignmentExpression,
        TokenKind.PercentEqual => SyntaxKind.ModAssignmentExpression,
        TokenKind.AndEqual => SyntaxKind.AndAssignmentExpression,
        TokenKind.OrEqual => SyntaxKind.OrAssignmentExpression,
        TokenKind.XorEqual => SyntaxKind.XorAssignmentExpression,
        TokenKind.LeftShiftEqual => SyntaxKind.LogicalLeftShiftAssignmentExpression,
        TokenKind.TripleLeftShiftEqual => SyntaxKind.ArithmeticLeftShiftAssignmentExpression,
        TokenKind.RightShiftEqual => SyntaxKind.LogicalRightShiftAssignmentExpression,
        TokenKind.TripleRightShiftEqual => SyntaxKind.ArithmeticRightShiftAssignmentExpression,
        TokenKind.DistKeyword => SyntaxKind.ExpressionOrDist,
        _ => SyntaxKind.Unknown,
    };

    public static SyntaxKind GetBinarySequenceExpr(TokenKind kind) => kind switch
    {
        TokenKind.AndKeyword => SyntaxKind.AndSequenceExpr,
        TokenKind.OrKeyword => SyntaxKind.OrSequenceExpr,
        TokenKind.IntersectKeyword => SyntaxKind.IntersectSequenceExpr,
        TokenKind.ThroughoutKeyword => SyntaxKind.ThroughoutSequenceExpr,
        TokenKind.WithinKeyword => SyntaxKind.WithinSequenceExpr,
        _ => SyntaxKind.Unknown,
    };

    public static SyntaxKind GetBinaryPropertyExpr(TokenKind kind) => kind switch
    {
        TokenKind.AndKeyword => SyntaxKind.AndPropertyExpr,
        TokenKind.OrKeyword => SyntaxKind.OrPropertyExpr,
        TokenKind.IffKeyword => SyntaxKind.IffPropertyExpr,
        TokenKind.UntilKeyword => SyntaxKind.UntilPropertyExpr,
        TokenKind.SUntilKeyword => SyntaxKind.SUntilPropertyExpr,
        TokenKind.UntilWithKeyword => SyntaxKind.UntilWithPropertyExpr,
        TokenKind.SUntilWithKeyword => SyntaxKind.SUntilWithPropertyExpr,
        TokenKind.ImpliesKeyword => SyntaxKind.ImpliesPropertyExpr,
        TokenKind.OrMinusArrow or TokenKind.OrEqualsArrow => SyntaxKind.ImplicationPropertyExpr,
        TokenKind.HashMinusHash or TokenKind.HashEqualsHash => SyntaxKind.FollowedByPropertyExpr,
        _ => SyntaxKind.Unknown,
    };

    public static SyntaxKind GetKeywordNameExpression(TokenKind kind) => kind switch
    {
        TokenKind.UnitSystemName => SyntaxKind.UnitScope,
        TokenKind.RootSystemName => SyntaxKind.RootScope,
        TokenKind.LocalKeyword => SyntaxKind.LocalScope,
        TokenKind.ThisKeyword => SyntaxKind.ThisHandle,
        TokenKind.SuperKeyword => SyntaxKind.SuperHandle,
        TokenKind.UniqueKeyword => SyntaxKind.ArrayUniqueMethod,
        TokenKind.AndKeyword => SyntaxKind.ArrayAndMethod,
        TokenKind.OrKeyword => SyntaxKind.ArrayOrMethod,
        TokenKind.XorKeyword => SyntaxKind.ArrayXorMethod,
        TokenKind.NewKeyword => SyntaxKind.ConstructorName,
        _ => SyntaxKind.Unknown,
    };

    public static int GetPrecedence(SyntaxKind kind) => kind switch
    {
        SyntaxKind.AssignmentExpression
        or SyntaxKind.AddAssignmentExpression
        or SyntaxKind.SubtractAssignmentExpression
        or SyntaxKind.MultiplyAssignmentExpression
        or SyntaxKind.DivideAssignmentExpression
        or SyntaxKind.ModAssignmentExpression
        or SyntaxKind.AndAssignmentExpression
        or SyntaxKind.OrAssignmentExpression
        or SyntaxKind.XorAssignmentExpression
        or SyntaxKind.LogicalLeftShiftAssignmentExpression
        or SyntaxKind.LogicalRightShiftAssignmentExpression
        or SyntaxKind.ArithmeticLeftShiftAssignmentExpression
        or SyntaxKind.ArithmeticRightShiftAssignmentExpression
        or SyntaxKind.NonblockingAssignmentExpression
        or SyntaxKind.ImplicationPropertyExpr
        or SyntaxKind.FollowedByPropertyExpr => 1,
        SyntaxKind.LogicalImplicationExpression
        or SyntaxKind.LogicalEquivalenceExpression
        or SyntaxKind.UntilPropertyExpr
        or SyntaxKind.SUntilPropertyExpr
        or SyntaxKind.UntilWithPropertyExpr
        or SyntaxKind.SUntilWithPropertyExpr
        or SyntaxKind.ImpliesPropertyExpr => 2,
        SyntaxKind.LogicalOrExpression or SyntaxKind.IffPropertyExpr => 4,
        SyntaxKind.LogicalAndExpression or SyntaxKind.OrPropertyExpr or SyntaxKind.OrSequenceExpr => 5,
        SyntaxKind.BinaryOrExpression or SyntaxKind.AndPropertyExpr or SyntaxKind.AndSequenceExpr => 6,
        SyntaxKind.BinaryXorExpression or SyntaxKind.BinaryXnorExpression or SyntaxKind.IntersectSequenceExpr => 7,
        SyntaxKind.BinaryAndExpression or SyntaxKind.WithinSequenceExpr => 8,
        SyntaxKind.EqualityExpression
        or SyntaxKind.InequalityExpression
        or SyntaxKind.CaseEqualityExpression
        or SyntaxKind.CaseInequalityExpression
        or SyntaxKind.WildcardEqualityExpression
        or SyntaxKind.WildcardInequalityExpression
        or SyntaxKind.ThroughoutSequenceExpr => 9,
        SyntaxKind.LessThanExpression
        or SyntaxKind.LessThanEqualExpression
        or SyntaxKind.GreaterThanExpression
        or SyntaxKind.GreaterThanEqualExpression
        or SyntaxKind.InsideExpression
        or SyntaxKind.ExpressionOrDist => 10,
        SyntaxKind.LogicalShiftLeftExpression
        or SyntaxKind.LogicalShiftRightExpression
        or SyntaxKind.ArithmeticShiftLeftExpression
        or SyntaxKind.ArithmeticShiftRightExpression => 11,
        SyntaxKind.AddExpression or SyntaxKind.SubtractExpression => 12,
        SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression or SyntaxKind.ModExpression => 13,
        SyntaxKind.PowerExpression => 14,
        SyntaxKind.UnaryPlusExpression
        or SyntaxKind.UnaryMinusExpression
        or SyntaxKind.UnaryLogicalNotExpression
        or SyntaxKind.UnaryBitwiseNotExpression
        or SyntaxKind.UnaryBitwiseAndExpression
        or SyntaxKind.UnaryBitwiseNandExpression
        or SyntaxKind.UnaryBitwiseOrExpression
        or SyntaxKind.UnaryBitwiseNorExpression
        or SyntaxKind.UnaryBitwiseXorExpression
        or SyntaxKind.UnaryBitwiseXnorExpression
        or SyntaxKind.UnaryPreincrementExpression
        or SyntaxKind.UnaryPredecrementExpression => 15,
        _ => 0,
    };

    public static bool IsRightAssociative(SyntaxKind kind) => kind is
        SyntaxKind.LogicalImplicationExpression
        or SyntaxKind.LogicalEquivalenceExpression
        or SyntaxKind.ThroughoutSequenceExpr
        or SyntaxKind.IffPropertyExpr
        or SyntaxKind.UntilPropertyExpr
        or SyntaxKind.SUntilPropertyExpr
        or SyntaxKind.UntilWithPropertyExpr
        or SyntaxKind.SUntilWithPropertyExpr
        or SyntaxKind.ImpliesPropertyExpr
        or SyntaxKind.ImplicationPropertyExpr
        or SyntaxKind.FollowedByPropertyExpr;

    public static bool IsPossibleDataType(TokenKind kind) => kind is
        TokenKind.BitKeyword or TokenKind.LogicKeyword or TokenKind.RegKeyword
        or TokenKind.ByteKeyword or TokenKind.ShortIntKeyword or TokenKind.IntKeyword
        or TokenKind.LongIntKeyword or TokenKind.IntegerKeyword or TokenKind.TimeKeyword
        or TokenKind.ShortRealKeyword or TokenKind.RealKeyword or TokenKind.RealTimeKeyword
        or TokenKind.StringKeyword or TokenKind.ConstKeyword or TokenKind.SignedKeyword
        or TokenKind.UnsignedKeyword or TokenKind.StructKeyword or TokenKind.UnionKeyword
        or TokenKind.EnumKeyword or TokenKind.CHandleKeyword or TokenKind.VirtualKeyword
        or TokenKind.EventKeyword or TokenKind.TypeKeyword or TokenKind.VoidKeyword
        or TokenKind.Identifier or TokenKind.UnitSystemName or TokenKind.OpenBracket;

    public static bool IsPossibleExpression(TokenKind kind) => kind is
        TokenKind.TaggedKeyword or TokenKind.StringLiteral or TokenKind.IntegerLiteral
        or TokenKind.UnbasedUnsizedLiteral or TokenKind.IntegerBase or TokenKind.RealLiteral
        or TokenKind.TimeLiteral or TokenKind.NullKeyword or TokenKind.Dollar
        or TokenKind.LocalKeyword or TokenKind.OpenParenthesis or TokenKind.OpenBrace
        or TokenKind.OpenBracket or TokenKind.UnitSystemName or TokenKind.ThisKeyword
        or TokenKind.SuperKeyword or TokenKind.Identifier or TokenKind.SystemIdentifier
        or TokenKind.RootSystemName or TokenKind.Hash or TokenKind.DoubleHash
        or TokenKind.At or TokenKind.RepeatKeyword or TokenKind.TypeKeyword
        or TokenKind.ApostropheOpenBrace or TokenKind.NewKeyword or TokenKind.DoubleColon
        or TokenKind.Question or TokenKind.MatchesKeyword or TokenKind.TripleAnd
        or TokenKind.InsideKeyword or TokenKind.DistKeyword
        || IsPossibleDataType(kind)
        || GetUnaryPrefixExpression(kind) != SyntaxKind.Unknown
        || GetBinaryExpression(kind) != SyntaxKind.Unknown;

    public static bool IsPossibleStatement(TokenKind kind) => kind is
        TokenKind.Identifier or TokenKind.SystemIdentifier or TokenKind.ThisKeyword
        or TokenKind.SuperKeyword or TokenKind.UnitSystemName or TokenKind.RootSystemName
        or TokenKind.OpenBrace or TokenKind.ApostropheOpenBrace or TokenKind.AssignKeyword
        or TokenKind.DeassignKeyword or TokenKind.ForceKeyword or TokenKind.ReleaseKeyword
        or TokenKind.UniqueKeyword or TokenKind.Unique0Keyword or TokenKind.PriorityKeyword
        or TokenKind.CaseKeyword or TokenKind.CaseXKeyword or TokenKind.CaseZKeyword
        or TokenKind.IfKeyword or TokenKind.DoublePlus or TokenKind.DoubleMinus
        or TokenKind.VoidKeyword or TokenKind.TypeKeyword or TokenKind.DisableKeyword
        or TokenKind.MinusArrow or TokenKind.MinusDoubleArrow or TokenKind.ForeverKeyword
        or TokenKind.RepeatKeyword or TokenKind.WhileKeyword or TokenKind.ForKeyword
        or TokenKind.DoKeyword or TokenKind.ForeachKeyword or TokenKind.ReturnKeyword
        or TokenKind.BreakKeyword or TokenKind.ContinueKeyword or TokenKind.ForkKeyword
        or TokenKind.Hash or TokenKind.DoubleHash or TokenKind.At or TokenKind.BeginKeyword
        or TokenKind.WaitKeyword or TokenKind.WaitOrderKeyword or TokenKind.AssertKeyword
        or TokenKind.AssumeKeyword or TokenKind.CoverKeyword or TokenKind.RestrictKeyword
        or TokenKind.RandSequenceKeyword or TokenKind.RandCaseKeyword or TokenKind.ExpectKeyword
        or TokenKind.OpenParenthesis or TokenKind.Semicolon;

    public static SyntaxKind GetIntegerType(TokenKind kind) => kind switch
    {
        TokenKind.BitKeyword => SyntaxKind.BitType,
        TokenKind.LogicKeyword => SyntaxKind.LogicType,
        TokenKind.RegKeyword => SyntaxKind.RegType,
        TokenKind.ByteKeyword => SyntaxKind.ByteType,
        TokenKind.ShortIntKeyword => SyntaxKind.ShortIntType,
        TokenKind.IntKeyword => SyntaxKind.IntType,
        TokenKind.LongIntKeyword => SyntaxKind.LongIntType,
        TokenKind.IntegerKeyword => SyntaxKind.IntegerType,
        TokenKind.TimeKeyword => SyntaxKind.TimeType,
        _ => SyntaxKind.Unknown,
    };

    public static SyntaxKind GetKeywordType(TokenKind kind) => kind switch
    {
        TokenKind.ShortRealKeyword => SyntaxKind.ShortRealType,
        TokenKind.RealKeyword => SyntaxKind.RealType,
        TokenKind.RealTimeKeyword => SyntaxKind.RealTimeType,
        TokenKind.StringKeyword => SyntaxKind.StringType,
        TokenKind.CHandleKeyword => SyntaxKind.CHandleType,
        TokenKind.EventKeyword => SyntaxKind.EventType,
        TokenKind.VoidKeyword => SyntaxKind.VoidType,
        _ => SyntaxKind.Unknown,
    };

    public static SyntaxKind GetProceduralBlockKind(TokenKind kind) => kind switch
    {
        TokenKind.InitialKeyword => SyntaxKind.InitialBlock,
        TokenKind.FinalKeyword => SyntaxKind.FinalBlock,
        TokenKind.AlwaysKeyword => SyntaxKind.AlwaysBlock,
        TokenKind.AlwaysCombKeyword => SyntaxKind.AlwaysCombBlock,
        TokenKind.AlwaysFFKeyword => SyntaxKind.AlwaysFFBlock,
        TokenKind.AlwaysLatchKeyword => SyntaxKind.AlwaysLatchBlock,
        _ => SyntaxKind.Unknown,
    };

    public static SyntaxKind GetModuleHeaderKind(TokenKind kind) => kind switch
    {
        TokenKind.ModuleKeyword or TokenKind.MacromoduleKeyword => SyntaxKind.ModuleHeader,
        TokenKind.ProgramKeyword => SyntaxKind.ProgramHeader,
        TokenKind.InterfaceKeyword => SyntaxKind.InterfaceHeader,
        TokenKind.PackageKeyword => SyntaxKind.PackageHeader,
        _ => SyntaxKind.Unknown,
    };

    public static SyntaxKind GetModuleDeclarationKind(TokenKind kind) => kind switch
    {
        TokenKind.ModuleKeyword or TokenKind.MacromoduleKeyword => SyntaxKind.ModuleDeclaration,
        TokenKind.ProgramKeyword => SyntaxKind.ProgramDeclaration,
        TokenKind.InterfaceKeyword => SyntaxKind.InterfaceDeclaration,
        TokenKind.PackageKeyword => SyntaxKind.PackageDeclaration,
        _ => SyntaxKind.Unknown,
    };

    public static TokenKind GetModuleEndKind(TokenKind kind) => kind switch
    {
        TokenKind.ModuleKeyword or TokenKind.MacromoduleKeyword => TokenKind.EndModuleKeyword,
        TokenKind.ProgramKeyword => TokenKind.EndProgramKeyword,
        TokenKind.InterfaceKeyword => TokenKind.EndInterfaceKeyword,
        TokenKind.PackageKeyword => TokenKind.EndPackageKeyword,
        _ => TokenKind.Unknown,
    };

    public static bool IsNetType(TokenKind kind) => kind is
        TokenKind.Supply0Keyword or TokenKind.Supply1Keyword or TokenKind.TriKeyword
        or TokenKind.TriAndKeyword or TokenKind.TriOrKeyword or TokenKind.TriRegKeyword
        or TokenKind.Tri0Keyword or TokenKind.Tri1Keyword or TokenKind.UWireKeyword
        or TokenKind.WireKeyword or TokenKind.WAndKeyword or TokenKind.WOrKeyword
        or TokenKind.InterconnectKeyword;

    public static bool IsPortDirection(TokenKind kind) => kind is
        TokenKind.InputKeyword or TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword;

    public static bool IsPossibleModportPort(TokenKind kind) => kind is
        TokenKind.OpenParenthesis or TokenKind.InputKeyword or TokenKind.OutputKeyword
        or TokenKind.InOutKeyword or TokenKind.RefKeyword or TokenKind.ClockingKeyword
        or TokenKind.ImportKeyword or TokenKind.ExportKeyword or TokenKind.Comma;

    public static bool IsPossibleVectorDigit(TokenKind kind) => kind is
        TokenKind.IntegerLiteral or TokenKind.Question or TokenKind.RealLiteral or TokenKind.Identifier;

    public static bool IsEndKeyword(TokenKind kind) => kind is
        TokenKind.EndKeyword or TokenKind.EndCaseKeyword or TokenKind.EndCheckerKeyword
        or TokenKind.EndClassKeyword or TokenKind.EndClockingKeyword or TokenKind.EndConfigKeyword
        or TokenKind.EndFunctionKeyword or TokenKind.EndGenerateKeyword or TokenKind.EndGroupKeyword
        or TokenKind.EndInterfaceKeyword or TokenKind.EndModuleKeyword or TokenKind.EndPackageKeyword
        or TokenKind.EndPrimitiveKeyword or TokenKind.EndProgramKeyword or TokenKind.EndPropertyKeyword
        or TokenKind.EndSpecifyKeyword or TokenKind.EndSequenceKeyword or TokenKind.EndTableKeyword
        or TokenKind.EndTaskKeyword or TokenKind.JoinAnyKeyword or TokenKind.JoinKeyword
        or TokenKind.JoinNoneKeyword;

    public static bool IsDeclarationModifier(TokenKind kind) => kind is
        TokenKind.ConstKeyword or TokenKind.VarKeyword or TokenKind.StaticKeyword or TokenKind.AutomaticKeyword;

    public static bool IsLifetimeModifier(TokenKind kind) => kind is
        TokenKind.StaticKeyword or TokenKind.AutomaticKeyword;

    public static bool IsMemberQualifier(TokenKind kind) => kind is
        TokenKind.ConstKeyword or TokenKind.RandKeyword or TokenKind.RandCKeyword
        or TokenKind.PureKeyword or TokenKind.VirtualKeyword or TokenKind.ExternKeyword
        or TokenKind.StaticKeyword or TokenKind.LocalKeyword or TokenKind.ProtectedKeyword;

    public static bool IsDriveStrength(TokenKind kind) => kind is
        TokenKind.Supply0Keyword or TokenKind.Strong0Keyword or TokenKind.Pull0Keyword
        or TokenKind.Weak0Keyword or TokenKind.HighZ0Keyword or TokenKind.Supply1Keyword
        or TokenKind.Strong1Keyword or TokenKind.Pull1Keyword or TokenKind.Weak1Keyword
        or TokenKind.HighZ1Keyword;

    public static bool IsChargeStrength(TokenKind kind) => kind is
        TokenKind.SmallKeyword or TokenKind.MediumKeyword or TokenKind.LargeKeyword;

    public static bool IsGateType(TokenKind kind) => kind is
        TokenKind.CmosKeyword or TokenKind.RcmosKeyword or TokenKind.NmosKeyword
        or TokenKind.PmosKeyword or TokenKind.RnmosKeyword or TokenKind.RpmosKeyword
        or TokenKind.BufIf0Keyword or TokenKind.BufIf1Keyword or TokenKind.NotIf0Keyword
        or TokenKind.NotIf1Keyword or TokenKind.AndKeyword or TokenKind.NandKeyword
        or TokenKind.OrKeyword or TokenKind.NorKeyword or TokenKind.XorKeyword
        or TokenKind.XnorKeyword or TokenKind.BufKeyword or TokenKind.NotKeyword
        or TokenKind.TranIf0Keyword or TokenKind.TranIf1Keyword or TokenKind.RtranIf0Keyword
        or TokenKind.RtranIf1Keyword or TokenKind.TranKeyword or TokenKind.RtranKeyword
        or TokenKind.PullDownKeyword or TokenKind.PullUpKeyword;

    public static bool IsPossibleDelayOrEventControl(TokenKind kind) => kind is
        TokenKind.Hash or TokenKind.DoubleHash or TokenKind.At or TokenKind.RepeatKeyword;

    public static bool IsPossiblePattern(TokenKind kind) => kind switch
    {
        TokenKind.Dot or TokenKind.ApostropheOpenBrace => true,
        TokenKind.TripleAnd => false,
        _ => IsPossibleExpression(kind),
    };

    public static bool IsAssignmentOperator(SyntaxKind kind) => kind is
        SyntaxKind.AssignmentExpression or SyntaxKind.AddAssignmentExpression
        or SyntaxKind.SubtractAssignmentExpression or SyntaxKind.MultiplyAssignmentExpression
        or SyntaxKind.DivideAssignmentExpression or SyntaxKind.ModAssignmentExpression
        or SyntaxKind.AndAssignmentExpression or SyntaxKind.OrAssignmentExpression
        or SyntaxKind.XorAssignmentExpression or SyntaxKind.LogicalLeftShiftAssignmentExpression
        or SyntaxKind.LogicalRightShiftAssignmentExpression
        or SyntaxKind.ArithmeticLeftShiftAssignmentExpression
        or SyntaxKind.ArithmeticRightShiftAssignmentExpression
        or SyntaxKind.NonblockingAssignmentExpression;

    public static bool IsEndOfAttribute(TokenKind kind) => kind is
        TokenKind.Star or TokenKind.CloseParenthesis or TokenKind.Semicolon
        or TokenKind.PrimitiveKeyword or TokenKind.ProgramKeyword or TokenKind.InterfaceKeyword
        or TokenKind.PackageKeyword or TokenKind.CheckerKeyword or TokenKind.GenerateKeyword
        or TokenKind.ModuleKeyword or TokenKind.ClassKeyword;
}
