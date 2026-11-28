//! Syntax-level predicates, operator precedence, associativity, and token-to-SyntaxKind mappings.
//! Ported from upstream slang::syntax::SyntaxFacts.

use crate::parsing::token_kind::TokenKind;
use crate::syntax::syntax_kind::SyntaxKind;

pub struct SyntaxFacts;

impl SyntaxFacts {
    pub const fn get_unary_prefix_expression(kind: TokenKind) -> SyntaxKind {
        match kind {
            TokenKind::Plus => SyntaxKind::UnaryPlusExpression,
            TokenKind::Minus => SyntaxKind::UnaryMinusExpression,
            TokenKind::And => SyntaxKind::UnaryBitwiseAndExpression,
            TokenKind::TildeAnd => SyntaxKind::UnaryBitwiseNandExpression,
            TokenKind::Or => SyntaxKind::UnaryBitwiseOrExpression,
            TokenKind::TildeOr => SyntaxKind::UnaryBitwiseNorExpression,
            TokenKind::Xor => SyntaxKind::UnaryBitwiseXorExpression,
            TokenKind::XorTilde | TokenKind::TildeXor => SyntaxKind::UnaryBitwiseXnorExpression,
            TokenKind::DoublePlus => SyntaxKind::UnaryPreincrementExpression,
            TokenKind::DoubleMinus => SyntaxKind::UnaryPredecrementExpression,
            TokenKind::Tilde => SyntaxKind::UnaryBitwiseNotExpression,
            TokenKind::Exclamation => SyntaxKind::UnaryLogicalNotExpression,
            _ => SyntaxKind::Unknown,
        }
    }

    pub const fn get_unary_postfix_expression(kind: TokenKind) -> SyntaxKind {
        match kind {
            TokenKind::DoublePlus => SyntaxKind::PostincrementExpression,
            TokenKind::DoubleMinus => SyntaxKind::PostdecrementExpression,
            _ => SyntaxKind::Unknown,
        }
    }

    pub const fn get_literal_expression(kind: TokenKind) -> SyntaxKind {
        match kind {
            TokenKind::StringLiteral => SyntaxKind::StringLiteralExpression,
            TokenKind::IntegerLiteral => SyntaxKind::IntegerLiteralExpression,
            TokenKind::UnbasedUnsizedLiteral => SyntaxKind::UnbasedUnsizedLiteralExpression,
            TokenKind::RealLiteral => SyntaxKind::RealLiteralExpression,
            TokenKind::TimeLiteral => SyntaxKind::TimeLiteralExpression,
            TokenKind::NullKeyword => SyntaxKind::NullLiteralExpression,
            TokenKind::Dollar => SyntaxKind::WildcardLiteralExpression,
            _ => SyntaxKind::Unknown,
        }
    }

    pub const fn get_binary_expression(kind: TokenKind) -> SyntaxKind {
        match kind {
            TokenKind::Plus => SyntaxKind::AddExpression,
            TokenKind::Minus => SyntaxKind::SubtractExpression,
            TokenKind::Star => SyntaxKind::MultiplyExpression,
            TokenKind::Slash => SyntaxKind::DivideExpression,
            TokenKind::Percent => SyntaxKind::ModExpression,
            TokenKind::DoubleStar => SyntaxKind::PowerExpression,
            TokenKind::DoubleEquals => SyntaxKind::EqualityExpression,
            TokenKind::ExclamationEquals => SyntaxKind::InequalityExpression,
            TokenKind::TripleEquals => SyntaxKind::CaseEqualityExpression,
            TokenKind::ExclamationDoubleEquals => SyntaxKind::CaseInequalityExpression,
            TokenKind::DoubleEqualsQuestion => SyntaxKind::WildcardEqualityExpression,
            TokenKind::ExclamationEqualsQuestion => SyntaxKind::WildcardInequalityExpression,
            TokenKind::DoubleAnd => SyntaxKind::LogicalAndExpression,
            TokenKind::DoubleOr => SyntaxKind::LogicalOrExpression,
            TokenKind::MinusArrow => SyntaxKind::LogicalImplicationExpression,
            TokenKind::LessThanMinusArrow => SyntaxKind::LogicalEquivalenceExpression,
            TokenKind::LessThan => SyntaxKind::LessThanExpression,
            TokenKind::LessThanEquals => SyntaxKind::LessThanEqualExpression,
            TokenKind::GreaterThan => SyntaxKind::GreaterThanExpression,
            TokenKind::GreaterThanEquals => SyntaxKind::GreaterThanEqualExpression,
            TokenKind::And => SyntaxKind::BinaryAndExpression,
            TokenKind::Or => SyntaxKind::BinaryOrExpression,
            TokenKind::Xor => SyntaxKind::BinaryXorExpression,
            TokenKind::XorTilde | TokenKind::TildeXor => SyntaxKind::BinaryXnorExpression,
            TokenKind::RightShift => SyntaxKind::LogicalShiftRightExpression,
            TokenKind::TripleRightShift => SyntaxKind::ArithmeticShiftRightExpression,
            TokenKind::LeftShift => SyntaxKind::LogicalShiftLeftExpression,
            TokenKind::TripleLeftShift => SyntaxKind::ArithmeticShiftLeftExpression,
            TokenKind::InsideKeyword => SyntaxKind::InsideExpression,
            TokenKind::Equals => SyntaxKind::AssignmentExpression,
            TokenKind::PlusEqual => SyntaxKind::AddAssignmentExpression,
            TokenKind::MinusEqual => SyntaxKind::SubtractAssignmentExpression,
            TokenKind::StarEqual => SyntaxKind::MultiplyAssignmentExpression,
            TokenKind::SlashEqual => SyntaxKind::DivideAssignmentExpression,
            TokenKind::PercentEqual => SyntaxKind::ModAssignmentExpression,
            TokenKind::AndEqual => SyntaxKind::AndAssignmentExpression,
            TokenKind::OrEqual => SyntaxKind::OrAssignmentExpression,
            TokenKind::XorEqual => SyntaxKind::XorAssignmentExpression,
            TokenKind::LeftShiftEqual => SyntaxKind::LogicalLeftShiftAssignmentExpression,
            TokenKind::TripleLeftShiftEqual => SyntaxKind::ArithmeticLeftShiftAssignmentExpression,
            TokenKind::RightShiftEqual => SyntaxKind::LogicalRightShiftAssignmentExpression,
            TokenKind::TripleRightShiftEqual => SyntaxKind::ArithmeticRightShiftAssignmentExpression,
            TokenKind::DistKeyword => SyntaxKind::ExpressionOrDist,
            _ => SyntaxKind::Unknown,
        }
    }

    pub const fn get_binary_sequence_expr(kind: TokenKind) -> SyntaxKind {
        match kind {
            TokenKind::AndKeyword => SyntaxKind::AndSequenceExpr,
            TokenKind::OrKeyword => SyntaxKind::OrSequenceExpr,
            TokenKind::IntersectKeyword => SyntaxKind::IntersectSequenceExpr,
            TokenKind::ThroughoutKeyword => SyntaxKind::ThroughoutSequenceExpr,
            TokenKind::WithinKeyword => SyntaxKind::WithinSequenceExpr,
            _ => SyntaxKind::Unknown,
        }
    }

    pub const fn get_binary_property_expr(kind: TokenKind) -> SyntaxKind {
        match kind {
            TokenKind::AndKeyword => SyntaxKind::AndPropertyExpr,
            TokenKind::OrKeyword => SyntaxKind::OrPropertyExpr,
            TokenKind::IffKeyword => SyntaxKind::IffPropertyExpr,
            TokenKind::UntilKeyword => SyntaxKind::UntilPropertyExpr,
            TokenKind::SUntilKeyword => SyntaxKind::SUntilPropertyExpr,
            TokenKind::UntilWithKeyword => SyntaxKind::UntilWithPropertyExpr,
            TokenKind::SUntilWithKeyword => SyntaxKind::SUntilWithPropertyExpr,
            TokenKind::ImpliesKeyword => SyntaxKind::ImpliesPropertyExpr,
            TokenKind::OrMinusArrow | TokenKind::OrEqualsArrow => SyntaxKind::ImplicationPropertyExpr,
            TokenKind::HashMinusHash | TokenKind::HashEqualsHash => SyntaxKind::FollowedByPropertyExpr,
            _ => SyntaxKind::Unknown,
        }
    }

    pub const fn get_keyword_name_expression(kind: TokenKind) -> SyntaxKind {
        match kind {
            TokenKind::UnitSystemName => SyntaxKind::UnitScope,
            TokenKind::RootSystemName => SyntaxKind::RootScope,
            TokenKind::LocalKeyword => SyntaxKind::LocalScope,
            TokenKind::ThisKeyword => SyntaxKind::ThisHandle,
            TokenKind::SuperKeyword => SyntaxKind::SuperHandle,
            TokenKind::UniqueKeyword => SyntaxKind::ArrayUniqueMethod,
            TokenKind::AndKeyword => SyntaxKind::ArrayAndMethod,
            TokenKind::OrKeyword => SyntaxKind::ArrayOrMethod,
            TokenKind::XorKeyword => SyntaxKind::ArrayXorMethod,
            TokenKind::NewKeyword => SyntaxKind::ConstructorName,
            _ => SyntaxKind::Unknown,
        }
    }

    pub const fn is_special_method_name(kind: SyntaxKind) -> bool {
        matches!(
            kind,
            SyntaxKind::ArrayUniqueMethod
                | SyntaxKind::ArrayAndMethod
                | SyntaxKind::ArrayOrMethod
                | SyntaxKind::ArrayXorMethod
        )
    }

    pub const fn get_precedence(kind: SyntaxKind) -> u32 {
        match kind {
            SyntaxKind::AssignmentExpression
            | SyntaxKind::AddAssignmentExpression
            | SyntaxKind::SubtractAssignmentExpression
            | SyntaxKind::MultiplyAssignmentExpression
            | SyntaxKind::DivideAssignmentExpression
            | SyntaxKind::ModAssignmentExpression
            | SyntaxKind::AndAssignmentExpression
            | SyntaxKind::OrAssignmentExpression
            | SyntaxKind::XorAssignmentExpression
            | SyntaxKind::LogicalLeftShiftAssignmentExpression
            | SyntaxKind::LogicalRightShiftAssignmentExpression
            | SyntaxKind::ArithmeticLeftShiftAssignmentExpression
            | SyntaxKind::ArithmeticRightShiftAssignmentExpression
            | SyntaxKind::NonblockingAssignmentExpression
            | SyntaxKind::ImplicationPropertyExpr
            | SyntaxKind::FollowedByPropertyExpr => 1,
            SyntaxKind::LogicalImplicationExpression
            | SyntaxKind::LogicalEquivalenceExpression
            | SyntaxKind::UntilPropertyExpr
            | SyntaxKind::SUntilPropertyExpr
            | SyntaxKind::UntilWithPropertyExpr
            | SyntaxKind::SUntilWithPropertyExpr
            | SyntaxKind::ImpliesPropertyExpr => 2,
            // Level 3 is the conditional operator (?:)
            SyntaxKind::LogicalOrExpression | SyntaxKind::IffPropertyExpr => 4,
            SyntaxKind::LogicalAndExpression
            | SyntaxKind::OrPropertyExpr
            | SyntaxKind::OrSequenceExpr => 5,
            SyntaxKind::BinaryOrExpression
            | SyntaxKind::AndPropertyExpr
            | SyntaxKind::AndSequenceExpr => 6,
            SyntaxKind::BinaryXorExpression
            | SyntaxKind::BinaryXnorExpression
            | SyntaxKind::IntersectSequenceExpr => 7,
            SyntaxKind::BinaryAndExpression | SyntaxKind::WithinSequenceExpr => 8,
            SyntaxKind::EqualityExpression
            | SyntaxKind::InequalityExpression
            | SyntaxKind::CaseEqualityExpression
            | SyntaxKind::CaseInequalityExpression
            | SyntaxKind::WildcardEqualityExpression
            | SyntaxKind::WildcardInequalityExpression
            | SyntaxKind::ThroughoutSequenceExpr => 9,
            SyntaxKind::LessThanExpression
            | SyntaxKind::LessThanEqualExpression
            | SyntaxKind::GreaterThanExpression
            | SyntaxKind::GreaterThanEqualExpression
            | SyntaxKind::InsideExpression
            | SyntaxKind::ExpressionOrDist => 10,
            SyntaxKind::LogicalShiftLeftExpression
            | SyntaxKind::LogicalShiftRightExpression
            | SyntaxKind::ArithmeticShiftLeftExpression
            | SyntaxKind::ArithmeticShiftRightExpression => 11,
            SyntaxKind::AddExpression | SyntaxKind::SubtractExpression => 12,
            SyntaxKind::MultiplyExpression
            | SyntaxKind::DivideExpression
            | SyntaxKind::ModExpression => 13,
            SyntaxKind::PowerExpression => 14,
            SyntaxKind::UnaryPlusExpression
            | SyntaxKind::UnaryMinusExpression
            | SyntaxKind::UnaryLogicalNotExpression
            | SyntaxKind::UnaryBitwiseNotExpression
            | SyntaxKind::UnaryBitwiseAndExpression
            | SyntaxKind::UnaryBitwiseNandExpression
            | SyntaxKind::UnaryBitwiseOrExpression
            | SyntaxKind::UnaryBitwiseNorExpression
            | SyntaxKind::UnaryBitwiseXorExpression
            | SyntaxKind::UnaryBitwiseXnorExpression
            | SyntaxKind::UnaryPreincrementExpression
            | SyntaxKind::UnaryPredecrementExpression => 15,
            _ => 0,
        }
    }

    pub const fn is_right_associative(kind: SyntaxKind) -> bool {
        matches!(
            kind,
            SyntaxKind::LogicalImplicationExpression
                | SyntaxKind::LogicalEquivalenceExpression
                | SyntaxKind::ThroughoutSequenceExpr
                | SyntaxKind::IffPropertyExpr
                | SyntaxKind::UntilPropertyExpr
                | SyntaxKind::SUntilPropertyExpr
                | SyntaxKind::UntilWithPropertyExpr
                | SyntaxKind::SUntilWithPropertyExpr
                | SyntaxKind::ImpliesPropertyExpr
                | SyntaxKind::ImplicationPropertyExpr
                | SyntaxKind::FollowedByPropertyExpr
        )
    }

    pub const fn is_possible_data_type(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::BitKeyword
                | TokenKind::LogicKeyword
                | TokenKind::RegKeyword
                | TokenKind::ByteKeyword
                | TokenKind::ShortIntKeyword
                | TokenKind::IntKeyword
                | TokenKind::LongIntKeyword
                | TokenKind::IntegerKeyword
                | TokenKind::TimeKeyword
                | TokenKind::ShortRealKeyword
                | TokenKind::RealKeyword
                | TokenKind::RealTimeKeyword
                | TokenKind::StringKeyword
                | TokenKind::ConstKeyword
                | TokenKind::SignedKeyword
                | TokenKind::UnsignedKeyword
                | TokenKind::StructKeyword
                | TokenKind::UnionKeyword
                | TokenKind::EnumKeyword
                | TokenKind::CHandleKeyword
                | TokenKind::VirtualKeyword
                | TokenKind::EventKeyword
                | TokenKind::TypeKeyword
                | TokenKind::VoidKeyword
                | TokenKind::Identifier
                | TokenKind::UnitSystemName
                | TokenKind::OpenBracket
        )
    }

    pub const fn is_possible_expression(kind: TokenKind) -> bool {
        match kind {
            TokenKind::TaggedKeyword
            | TokenKind::StringLiteral
            | TokenKind::IntegerLiteral
            | TokenKind::UnbasedUnsizedLiteral
            | TokenKind::IntegerBase
            | TokenKind::RealLiteral
            | TokenKind::TimeLiteral
            | TokenKind::NullKeyword
            | TokenKind::Dollar
            | TokenKind::LocalKeyword
            | TokenKind::OpenParenthesis
            | TokenKind::OpenBrace
            | TokenKind::OpenBracket
            | TokenKind::UnitSystemName
            | TokenKind::ThisKeyword
            | TokenKind::SuperKeyword
            | TokenKind::Identifier
            | TokenKind::SystemIdentifier
            | TokenKind::RootSystemName
            | TokenKind::Hash
            | TokenKind::DoubleHash
            | TokenKind::At
            | TokenKind::RepeatKeyword
            | TokenKind::TypeKeyword
            | TokenKind::ApostropheOpenBrace
            | TokenKind::NewKeyword
            | TokenKind::DoubleColon
            | TokenKind::Question
            | TokenKind::MatchesKeyword
            | TokenKind::TripleAnd
            | TokenKind::InsideKeyword
            | TokenKind::DistKeyword => true,
            _ => {
                Self::is_possible_data_type(kind)
                    || !matches!(Self::get_unary_prefix_expression(kind), SyntaxKind::Unknown)
                    || !matches!(Self::get_binary_expression(kind), SyntaxKind::Unknown)
            }
        }
    }

    pub const fn is_possible_statement(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::Identifier
                | TokenKind::SystemIdentifier
                | TokenKind::ThisKeyword
                | TokenKind::SuperKeyword
                | TokenKind::UnitSystemName
                | TokenKind::RootSystemName
                | TokenKind::OpenBrace
                | TokenKind::ApostropheOpenBrace
                | TokenKind::AssignKeyword
                | TokenKind::DeassignKeyword
                | TokenKind::ForceKeyword
                | TokenKind::ReleaseKeyword
                | TokenKind::UniqueKeyword
                | TokenKind::Unique0Keyword
                | TokenKind::PriorityKeyword
                | TokenKind::CaseKeyword
                | TokenKind::CaseXKeyword
                | TokenKind::CaseZKeyword
                | TokenKind::IfKeyword
                | TokenKind::DoublePlus
                | TokenKind::DoubleMinus
                | TokenKind::VoidKeyword
                | TokenKind::TypeKeyword
                | TokenKind::DisableKeyword
                | TokenKind::MinusArrow
                | TokenKind::MinusDoubleArrow
                | TokenKind::ForeverKeyword
                | TokenKind::RepeatKeyword
                | TokenKind::WhileKeyword
                | TokenKind::ForKeyword
                | TokenKind::DoKeyword
                | TokenKind::ForeachKeyword
                | TokenKind::ReturnKeyword
                | TokenKind::BreakKeyword
                | TokenKind::ContinueKeyword
                | TokenKind::ForkKeyword
                | TokenKind::Hash
                | TokenKind::DoubleHash
                | TokenKind::At
                | TokenKind::BeginKeyword
                | TokenKind::WaitKeyword
                | TokenKind::WaitOrderKeyword
                | TokenKind::AssertKeyword
                | TokenKind::AssumeKeyword
                | TokenKind::CoverKeyword
                | TokenKind::RestrictKeyword
                | TokenKind::RandSequenceKeyword
                | TokenKind::RandCaseKeyword
                | TokenKind::ExpectKeyword
                | TokenKind::OpenParenthesis
                | TokenKind::Semicolon
        )
    }

    pub const fn get_integer_type(kind: TokenKind) -> SyntaxKind {
        match kind {
            TokenKind::BitKeyword => SyntaxKind::BitType,
            TokenKind::LogicKeyword => SyntaxKind::LogicType,
            TokenKind::RegKeyword => SyntaxKind::RegType,
            TokenKind::ByteKeyword => SyntaxKind::ByteType,
            TokenKind::ShortIntKeyword => SyntaxKind::ShortIntType,
            TokenKind::IntKeyword => SyntaxKind::IntType,
            TokenKind::LongIntKeyword => SyntaxKind::LongIntType,
            TokenKind::IntegerKeyword => SyntaxKind::IntegerType,
            TokenKind::TimeKeyword => SyntaxKind::TimeType,
            _ => SyntaxKind::Unknown,
        }
    }

    pub const fn get_keyword_type(kind: TokenKind) -> SyntaxKind {
        match kind {
            TokenKind::ShortRealKeyword => SyntaxKind::ShortRealType,
            TokenKind::RealKeyword => SyntaxKind::RealType,
            TokenKind::RealTimeKeyword => SyntaxKind::RealTimeType,
            TokenKind::StringKeyword => SyntaxKind::StringType,
            TokenKind::CHandleKeyword => SyntaxKind::CHandleType,
            TokenKind::EventKeyword => SyntaxKind::EventType,
            TokenKind::VoidKeyword => SyntaxKind::VoidType,
            _ => SyntaxKind::Unknown,
        }
    }

    pub const fn get_procedural_block_kind(kind: TokenKind) -> SyntaxKind {
        match kind {
            TokenKind::InitialKeyword => SyntaxKind::InitialBlock,
            TokenKind::FinalKeyword => SyntaxKind::FinalBlock,
            TokenKind::AlwaysKeyword => SyntaxKind::AlwaysBlock,
            TokenKind::AlwaysCombKeyword => SyntaxKind::AlwaysCombBlock,
            TokenKind::AlwaysFFKeyword => SyntaxKind::AlwaysFFBlock,
            TokenKind::AlwaysLatchKeyword => SyntaxKind::AlwaysLatchBlock,
            _ => SyntaxKind::Unknown,
        }
    }

    pub const fn get_module_header_kind(kind: TokenKind) -> SyntaxKind {
        match kind {
            TokenKind::ModuleKeyword | TokenKind::MacromoduleKeyword => SyntaxKind::ModuleHeader,
            TokenKind::ProgramKeyword => SyntaxKind::ProgramHeader,
            TokenKind::InterfaceKeyword => SyntaxKind::InterfaceHeader,
            TokenKind::PackageKeyword => SyntaxKind::PackageHeader,
            _ => SyntaxKind::Unknown,
        }
    }

    pub const fn get_module_declaration_kind(kind: TokenKind) -> SyntaxKind {
        match kind {
            TokenKind::ModuleKeyword | TokenKind::MacromoduleKeyword => SyntaxKind::ModuleDeclaration,
            TokenKind::ProgramKeyword => SyntaxKind::ProgramDeclaration,
            TokenKind::InterfaceKeyword => SyntaxKind::InterfaceDeclaration,
            TokenKind::PackageKeyword => SyntaxKind::PackageDeclaration,
            _ => SyntaxKind::Unknown,
        }
    }

    pub const fn get_module_end_kind(kind: TokenKind) -> TokenKind {
        match kind {
            TokenKind::ModuleKeyword | TokenKind::MacromoduleKeyword => TokenKind::EndModuleKeyword,
            TokenKind::ProgramKeyword => TokenKind::EndProgramKeyword,
            TokenKind::InterfaceKeyword => TokenKind::EndInterfaceKeyword,
            TokenKind::PackageKeyword => TokenKind::EndPackageKeyword,
            _ => TokenKind::Unknown,
        }
    }

    pub const fn get_delim_close_kind(kind: TokenKind) -> TokenKind {
        match kind {
            TokenKind::OpenParenthesis => TokenKind::CloseParenthesis,
            TokenKind::OpenBrace | TokenKind::ApostropheOpenBrace => TokenKind::CloseBrace,
            TokenKind::OpenBracket => TokenKind::CloseBracket,
            _ => TokenKind::Unknown,
        }
    }

    pub const fn get_skip_to_kind(kind: TokenKind) -> TokenKind {
        match kind {
            TokenKind::OpenParenthesis => TokenKind::CloseParenthesis,
            TokenKind::OpenBrace | TokenKind::ApostropheOpenBrace => TokenKind::CloseBrace,
            TokenKind::OpenBracket => TokenKind::CloseBracket,
            TokenKind::BeginKeyword => TokenKind::EndKeyword,
            TokenKind::CaseKeyword => TokenKind::EndCaseKeyword,
            TokenKind::CheckerKeyword => TokenKind::EndCheckerKeyword,
            TokenKind::ClassKeyword => TokenKind::EndClassKeyword,
            TokenKind::ClockingKeyword => TokenKind::EndClockingKeyword,
            TokenKind::ConfigKeyword => TokenKind::EndConfigKeyword,
            TokenKind::ForkKeyword => TokenKind::JoinKeyword,
            TokenKind::FunctionKeyword => TokenKind::EndFunctionKeyword,
            TokenKind::GenerateKeyword => TokenKind::EndGenerateKeyword,
            TokenKind::CoverGroupKeyword => TokenKind::EndGroupKeyword,
            TokenKind::InterfaceKeyword => TokenKind::EndInterfaceKeyword,
            TokenKind::ModuleKeyword | TokenKind::MacromoduleKeyword => TokenKind::EndModuleKeyword,
            TokenKind::PackageKeyword => TokenKind::EndPackageKeyword,
            TokenKind::PrimitiveKeyword => TokenKind::EndPrimitiveKeyword,
            TokenKind::ProgramKeyword => TokenKind::EndProgramKeyword,
            TokenKind::PropertyKeyword => TokenKind::EndPropertyKeyword,
            TokenKind::SpecifyKeyword => TokenKind::EndSpecifyKeyword,
            TokenKind::SequenceKeyword => TokenKind::EndSequenceKeyword,
            TokenKind::TableKeyword => TokenKind::EndTableKeyword,
            TokenKind::TaskKeyword => TokenKind::EndTaskKeyword,
            _ => TokenKind::Unknown,
        }
    }

    pub const fn is_net_type(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::Supply0Keyword
                | TokenKind::Supply1Keyword
                | TokenKind::TriKeyword
                | TokenKind::TriAndKeyword
                | TokenKind::TriOrKeyword
                | TokenKind::TriRegKeyword
                | TokenKind::Tri0Keyword
                | TokenKind::Tri1Keyword
                | TokenKind::UWireKeyword
                | TokenKind::WireKeyword
                | TokenKind::WAndKeyword
                | TokenKind::WOrKeyword
                | TokenKind::InterconnectKeyword
        )
    }

    pub const fn is_port_direction(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::InputKeyword
                | TokenKind::OutputKeyword
                | TokenKind::InOutKeyword
                | TokenKind::RefKeyword
        )
    }

    pub const fn is_possible_argument(kind: TokenKind) -> bool {
        match kind {
            TokenKind::Dot
            | TokenKind::Comma
            | TokenKind::FirstMatchKeyword
            | TokenKind::StrongKeyword
            | TokenKind::WeakKeyword
            | TokenKind::NotKeyword
            | TokenKind::IfKeyword
            | TokenKind::CaseKeyword
            | TokenKind::NextTimeKeyword
            | TokenKind::SNextTimeKeyword
            | TokenKind::AlwaysKeyword
            | TokenKind::SAlwaysKeyword
            | TokenKind::EventuallyKeyword
            | TokenKind::SEventuallyKeyword
            | TokenKind::AcceptOnKeyword
            | TokenKind::SyncAcceptOnKeyword
            | TokenKind::RejectOnKeyword
            | TokenKind::SyncRejectOnKeyword
            | TokenKind::EdgeKeyword
            | TokenKind::PosEdgeKeyword
            | TokenKind::NegEdgeKeyword => true,
            _ => Self::is_possible_expression(kind),
        }
    }

    pub const fn is_possible_param_assignment(kind: TokenKind) -> bool {
        matches!(kind, TokenKind::Dot | TokenKind::Comma) || Self::is_possible_expression(kind)
    }

    pub const fn is_possible_non_ansi_port(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::Dot | TokenKind::Comma | TokenKind::Identifier | TokenKind::OpenBrace
        )
    }

    pub const fn is_possible_ansi_port(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::InterfaceKeyword
                | TokenKind::Identifier
                | TokenKind::Dot
                | TokenKind::Comma
                | TokenKind::InputKeyword
                | TokenKind::OutputKeyword
                | TokenKind::InOutKeyword
                | TokenKind::RefKeyword
                | TokenKind::VarKeyword
                | TokenKind::OpenParenthesis
        ) || Self::is_net_type(kind)
            || Self::is_possible_data_type(kind)
    }

    pub const fn is_possible_udp_port(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::Identifier
                | TokenKind::InputKeyword
                | TokenKind::OutputKeyword
                | TokenKind::RegKeyword
                | TokenKind::Comma
                | TokenKind::OpenParenthesis
        )
    }

    pub const fn is_possible_modport_port(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::OpenParenthesis
                | TokenKind::InputKeyword
                | TokenKind::OutputKeyword
                | TokenKind::InOutKeyword
                | TokenKind::RefKeyword
                | TokenKind::ClockingKeyword
                | TokenKind::ImportKeyword
                | TokenKind::ExportKeyword
                | TokenKind::Comma
        )
    }

    pub const fn is_possible_function_port(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::Identifier
                | TokenKind::Comma
                | TokenKind::InputKeyword
                | TokenKind::OutputKeyword
                | TokenKind::InOutKeyword
                | TokenKind::RefKeyword
                | TokenKind::VarKeyword
                | TokenKind::ConstKeyword
                | TokenKind::OpenParenthesis
                | TokenKind::DefaultKeyword
        ) || Self::is_possible_data_type(kind)
    }

    pub const fn is_possible_vector_digit(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::IntegerLiteral
                | TokenKind::Question
                | TokenKind::RealLiteral
                | TokenKind::Identifier
        )
    }

    pub const fn is_end_keyword(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::EndKeyword
                | TokenKind::EndCaseKeyword
                | TokenKind::EndCheckerKeyword
                | TokenKind::EndClassKeyword
                | TokenKind::EndClockingKeyword
                | TokenKind::EndConfigKeyword
                | TokenKind::EndFunctionKeyword
                | TokenKind::EndGenerateKeyword
                | TokenKind::EndGroupKeyword
                | TokenKind::EndInterfaceKeyword
                | TokenKind::EndModuleKeyword
                | TokenKind::EndPackageKeyword
                | TokenKind::EndPrimitiveKeyword
                | TokenKind::EndProgramKeyword
                | TokenKind::EndPropertyKeyword
                | TokenKind::EndSpecifyKeyword
                | TokenKind::EndSequenceKeyword
                | TokenKind::EndTableKeyword
                | TokenKind::EndTaskKeyword
                | TokenKind::JoinAnyKeyword
                | TokenKind::JoinKeyword
                | TokenKind::JoinNoneKeyword
        )
    }

    pub const fn is_open_delim_or_keyword(kind: TokenKind) -> bool {
        !matches!(Self::get_skip_to_kind(kind), TokenKind::Unknown)
    }

    pub const fn is_close_delim_or_keyword(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::CloseBrace | TokenKind::CloseBracket | TokenKind::CloseParenthesis
        ) || Self::is_end_keyword(kind)
    }

    pub const fn is_matching_delims(open: TokenKind, close: TokenKind) -> bool {
        if Self::get_skip_to_kind(open) as u16 == close as u16 {
            return true;
        }
        matches!(
            (open, close),
            (
                TokenKind::ForkKeyword,
                TokenKind::JoinKeyword | TokenKind::JoinAnyKeyword | TokenKind::JoinNoneKeyword
            )
        )
    }

    pub const fn is_declaration_modifier(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::ConstKeyword
                | TokenKind::VarKeyword
                | TokenKind::StaticKeyword
                | TokenKind::AutomaticKeyword
        )
    }

    pub const fn is_lifetime_modifier(kind: TokenKind) -> bool {
        matches!(kind, TokenKind::StaticKeyword | TokenKind::AutomaticKeyword)
    }

    pub const fn is_member_qualifier(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::ConstKeyword
                | TokenKind::RandKeyword
                | TokenKind::RandCKeyword
                | TokenKind::PureKeyword
                | TokenKind::VirtualKeyword
                | TokenKind::ExternKeyword
                | TokenKind::StaticKeyword
                | TokenKind::LocalKeyword
                | TokenKind::ProtectedKeyword
        )
    }

    pub const fn is_method_qualifier(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::PureKeyword
                | TokenKind::VirtualKeyword
                | TokenKind::ExternKeyword
                | TokenKind::StaticKeyword
                | TokenKind::LocalKeyword
                | TokenKind::ProtectedKeyword
        )
    }

    pub const fn is_property_qualifier(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::ConstKeyword
                | TokenKind::RandKeyword
                | TokenKind::RandCKeyword
                | TokenKind::StaticKeyword
                | TokenKind::LocalKeyword
                | TokenKind::ProtectedKeyword
        )
    }

    pub const fn is_constraint_qualifier(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::StaticKeyword | TokenKind::PureKeyword | TokenKind::ExternKeyword
        )
    }

    pub const fn is_drive_strength(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::Supply0Keyword
                | TokenKind::Strong0Keyword
                | TokenKind::Pull0Keyword
                | TokenKind::Weak0Keyword
                | TokenKind::HighZ0Keyword
                | TokenKind::Supply1Keyword
                | TokenKind::Strong1Keyword
                | TokenKind::Pull1Keyword
                | TokenKind::Weak1Keyword
                | TokenKind::HighZ1Keyword
        )
    }

    pub const fn is_strength0(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::Strong0Keyword
                | TokenKind::Weak0Keyword
                | TokenKind::Pull0Keyword
                | TokenKind::Supply0Keyword
                | TokenKind::HighZ0Keyword
        )
    }

    pub const fn is_strength1(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::Strong1Keyword
                | TokenKind::Weak1Keyword
                | TokenKind::Pull1Keyword
                | TokenKind::Supply1Keyword
                | TokenKind::HighZ1Keyword
        )
    }

    pub const fn is_charge_strength(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::SmallKeyword | TokenKind::MediumKeyword | TokenKind::LargeKeyword
        )
    }

    pub const fn is_gate_type(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::CmosKeyword
                | TokenKind::RcmosKeyword
                | TokenKind::NmosKeyword
                | TokenKind::PmosKeyword
                | TokenKind::RnmosKeyword
                | TokenKind::RpmosKeyword
                | TokenKind::BufIf0Keyword
                | TokenKind::BufIf1Keyword
                | TokenKind::NotIf0Keyword
                | TokenKind::NotIf1Keyword
                | TokenKind::AndKeyword
                | TokenKind::NandKeyword
                | TokenKind::OrKeyword
                | TokenKind::NorKeyword
                | TokenKind::XorKeyword
                | TokenKind::XnorKeyword
                | TokenKind::BufKeyword
                | TokenKind::NotKeyword
                | TokenKind::TranIf0Keyword
                | TokenKind::TranIf1Keyword
                | TokenKind::RtranIf0Keyword
                | TokenKind::RtranIf1Keyword
                | TokenKind::TranKeyword
                | TokenKind::RtranKeyword
                | TokenKind::PullDownKeyword
                | TokenKind::PullUpKeyword
        )
    }

    pub const fn is_possible_delay_or_event_control(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::Hash | TokenKind::DoubleHash | TokenKind::At | TokenKind::RepeatKeyword
        )
    }

    pub const fn is_possible_pattern(kind: TokenKind) -> bool {
        match kind {
            TokenKind::Dot | TokenKind::ApostropheOpenBrace => true,
            TokenKind::TripleAnd => false,
            _ => Self::is_possible_expression(kind),
        }
    }

    pub const fn is_possible_parameter(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::ParameterKeyword
                | TokenKind::LocalParamKeyword
                | TokenKind::TypeKeyword
                | TokenKind::Comma
        ) || Self::is_possible_data_type(kind)
    }

    pub const fn is_possible_struct_member(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::OpenParenthesis | TokenKind::RandKeyword | TokenKind::RandCKeyword
        ) || Self::is_possible_data_type(kind)
    }

    pub const fn is_possible_port_connection(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::OpenParenthesis | TokenKind::Dot | TokenKind::Comma
        ) || Self::is_possible_argument(kind)
    }

    pub const fn is_assignment_operator(kind: SyntaxKind) -> bool {
        matches!(
            kind,
            SyntaxKind::AssignmentExpression
                | SyntaxKind::AddAssignmentExpression
                | SyntaxKind::SubtractAssignmentExpression
                | SyntaxKind::MultiplyAssignmentExpression
                | SyntaxKind::DivideAssignmentExpression
                | SyntaxKind::ModAssignmentExpression
                | SyntaxKind::AndAssignmentExpression
                | SyntaxKind::OrAssignmentExpression
                | SyntaxKind::XorAssignmentExpression
                | SyntaxKind::LogicalLeftShiftAssignmentExpression
                | SyntaxKind::LogicalRightShiftAssignmentExpression
                | SyntaxKind::ArithmeticLeftShiftAssignmentExpression
                | SyntaxKind::ArithmeticRightShiftAssignmentExpression
                | SyntaxKind::NonblockingAssignmentExpression
        )
    }

    pub const fn is_end_of_attribute(kind: TokenKind) -> bool {
        matches!(
            kind,
            TokenKind::Star
                | TokenKind::CloseParenthesis
                | TokenKind::Semicolon
                | TokenKind::PrimitiveKeyword
                | TokenKind::ProgramKeyword
                | TokenKind::InterfaceKeyword
                | TokenKind::PackageKeyword
                | TokenKind::CheckerKeyword
                | TokenKind::GenerateKeyword
                | TokenKind::ModuleKeyword
                | TokenKind::ClassKeyword
        )
    }
}
