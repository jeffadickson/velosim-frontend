#include "slang/syntax/syntax_facts.hpp"

namespace slang::syntax {

using TK = parsing::TokenKind;
using SK = SyntaxKind;

SK SyntaxFacts::get_unary_prefix_expression(TK kind) noexcept {
    switch (kind) {
        case TK::Plus: return SK::UnaryPlusExpression;
        case TK::Minus: return SK::UnaryMinusExpression;
        case TK::And: return SK::UnaryBitwiseAndExpression;
        case TK::TildeAnd: return SK::UnaryBitwiseNandExpression;
        case TK::Or: return SK::UnaryBitwiseOrExpression;
        case TK::TildeOr: return SK::UnaryBitwiseNorExpression;
        case TK::Xor: return SK::UnaryBitwiseXorExpression;
        case TK::XorTilde:
        case TK::TildeXor: return SK::UnaryBitwiseXnorExpression;
        case TK::DoublePlus: return SK::UnaryPreincrementExpression;
        case TK::DoubleMinus: return SK::UnaryPredecrementExpression;
        case TK::Tilde: return SK::UnaryBitwiseNotExpression;
        case TK::Exclamation: return SK::UnaryLogicalNotExpression;
        default: return SK::Unknown;
    }
}

SK SyntaxFacts::get_unary_postfix_expression(TK kind) noexcept {
    switch (kind) {
        case TK::DoublePlus: return SK::PostincrementExpression;
        case TK::DoubleMinus: return SK::PostdecrementExpression;
        default: return SK::Unknown;
    }
}

SK SyntaxFacts::get_literal_expression(TK kind) noexcept {
    switch (kind) {
        case TK::StringLiteral: return SK::StringLiteralExpression;
        case TK::IntegerLiteral: return SK::IntegerLiteralExpression;
        case TK::UnbasedUnsizedLiteral: return SK::UnbasedUnsizedLiteralExpression;
        case TK::RealLiteral: return SK::RealLiteralExpression;
        case TK::TimeLiteral: return SK::TimeLiteralExpression;
        case TK::NullKeyword: return SK::NullLiteralExpression;
        case TK::Dollar: return SK::WildcardLiteralExpression;
        default: return SK::Unknown;
    }
}

SK SyntaxFacts::get_binary_expression(TK kind) noexcept {
    switch (kind) {
        case TK::Plus: return SK::AddExpression;
        case TK::Minus: return SK::SubtractExpression;
        case TK::Star: return SK::MultiplyExpression;
        case TK::Slash: return SK::DivideExpression;
        case TK::Percent: return SK::ModExpression;
        case TK::DoubleStar: return SK::PowerExpression;
        case TK::DoubleEquals: return SK::EqualityExpression;
        case TK::ExclamationEquals: return SK::InequalityExpression;
        case TK::TripleEquals: return SK::CaseEqualityExpression;
        case TK::ExclamationDoubleEquals: return SK::CaseInequalityExpression;
        case TK::DoubleEqualsQuestion: return SK::WildcardEqualityExpression;
        case TK::ExclamationEqualsQuestion: return SK::WildcardInequalityExpression;
        case TK::DoubleAnd: return SK::LogicalAndExpression;
        case TK::DoubleOr: return SK::LogicalOrExpression;
        case TK::MinusArrow: return SK::LogicalImplicationExpression;
        case TK::LessThanMinusArrow: return SK::LogicalEquivalenceExpression;
        case TK::LessThan: return SK::LessThanExpression;
        case TK::LessThanEquals: return SK::LessThanEqualExpression;
        case TK::GreaterThan: return SK::GreaterThanExpression;
        case TK::GreaterThanEquals: return SK::GreaterThanEqualExpression;
        case TK::And: return SK::BinaryAndExpression;
        case TK::Or: return SK::BinaryOrExpression;
        case TK::Xor: return SK::BinaryXorExpression;
        case TK::XorTilde:
        case TK::TildeXor: return SK::BinaryXnorExpression;
        case TK::RightShift: return SK::LogicalShiftRightExpression;
        case TK::TripleRightShift: return SK::ArithmeticShiftRightExpression;
        case TK::LeftShift: return SK::LogicalShiftLeftExpression;
        case TK::TripleLeftShift: return SK::ArithmeticShiftLeftExpression;
        case TK::InsideKeyword: return SK::InsideExpression;
        case TK::Equals: return SK::AssignmentExpression;
        case TK::PlusEqual: return SK::AddAssignmentExpression;
        case TK::MinusEqual: return SK::SubtractAssignmentExpression;
        case TK::StarEqual: return SK::MultiplyAssignmentExpression;
        case TK::SlashEqual: return SK::DivideAssignmentExpression;
        case TK::PercentEqual: return SK::ModAssignmentExpression;
        case TK::AndEqual: return SK::AndAssignmentExpression;
        case TK::OrEqual: return SK::OrAssignmentExpression;
        case TK::XorEqual: return SK::XorAssignmentExpression;
        case TK::LeftShiftEqual: return SK::LogicalLeftShiftAssignmentExpression;
        case TK::TripleLeftShiftEqual: return SK::ArithmeticLeftShiftAssignmentExpression;
        case TK::RightShiftEqual: return SK::LogicalRightShiftAssignmentExpression;
        case TK::TripleRightShiftEqual: return SK::ArithmeticRightShiftAssignmentExpression;
        case TK::DistKeyword: return SK::ExpressionOrDist;
        default: return SK::Unknown;
    }
}

SK SyntaxFacts::get_binary_sequence_expr(TK kind) noexcept {
    switch (kind) {
        case TK::AndKeyword: return SK::AndSequenceExpr;
        case TK::OrKeyword: return SK::OrSequenceExpr;
        case TK::IntersectKeyword: return SK::IntersectSequenceExpr;
        case TK::ThroughoutKeyword: return SK::ThroughoutSequenceExpr;
        case TK::WithinKeyword: return SK::WithinSequenceExpr;
        default: return SK::Unknown;
    }
}

SK SyntaxFacts::get_binary_property_expr(TK kind) noexcept {
    switch (kind) {
        case TK::AndKeyword: return SK::AndPropertyExpr;
        case TK::OrKeyword: return SK::OrPropertyExpr;
        case TK::IffKeyword: return SK::IffPropertyExpr;
        case TK::UntilKeyword: return SK::UntilPropertyExpr;
        case TK::SUntilKeyword: return SK::SUntilPropertyExpr;
        case TK::UntilWithKeyword: return SK::UntilWithPropertyExpr;
        case TK::SUntilWithKeyword: return SK::SUntilWithPropertyExpr;
        case TK::ImpliesKeyword: return SK::ImpliesPropertyExpr;
        case TK::OrMinusArrow:
        case TK::OrEqualsArrow: return SK::ImplicationPropertyExpr;
        case TK::HashMinusHash:
        case TK::HashEqualsHash: return SK::FollowedByPropertyExpr;
        default: return SK::Unknown;
    }
}

SK SyntaxFacts::get_keyword_name_expression(TK kind) noexcept {
    switch (kind) {
        case TK::UnitSystemName: return SK::UnitScope;
        case TK::RootSystemName: return SK::RootScope;
        case TK::LocalKeyword: return SK::LocalScope;
        case TK::ThisKeyword: return SK::ThisHandle;
        case TK::SuperKeyword: return SK::SuperHandle;
        case TK::UniqueKeyword: return SK::ArrayUniqueMethod;
        case TK::AndKeyword: return SK::ArrayAndMethod;
        case TK::OrKeyword: return SK::ArrayOrMethod;
        case TK::XorKeyword: return SK::ArrayXorMethod;
        case TK::NewKeyword: return SK::ConstructorName;
        default: return SK::Unknown;
    }
}

int SyntaxFacts::get_precedence(SK kind) noexcept {
    switch (kind) {
        case SK::AssignmentExpression:
        case SK::AddAssignmentExpression:
        case SK::SubtractAssignmentExpression:
        case SK::MultiplyAssignmentExpression:
        case SK::DivideAssignmentExpression:
        case SK::ModAssignmentExpression:
        case SK::AndAssignmentExpression:
        case SK::OrAssignmentExpression:
        case SK::XorAssignmentExpression:
        case SK::LogicalLeftShiftAssignmentExpression:
        case SK::LogicalRightShiftAssignmentExpression:
        case SK::ArithmeticLeftShiftAssignmentExpression:
        case SK::ArithmeticRightShiftAssignmentExpression:
        case SK::NonblockingAssignmentExpression:
        case SK::ImplicationPropertyExpr:
        case SK::FollowedByPropertyExpr: return 1;
        case SK::LogicalImplicationExpression:
        case SK::LogicalEquivalenceExpression:
        case SK::UntilPropertyExpr:
        case SK::SUntilPropertyExpr:
        case SK::UntilWithPropertyExpr:
        case SK::SUntilWithPropertyExpr:
        case SK::ImpliesPropertyExpr: return 2;
        case SK::LogicalOrExpression:
        case SK::IffPropertyExpr: return 4;
        case SK::LogicalAndExpression:
        case SK::OrPropertyExpr:
        case SK::OrSequenceExpr: return 5;
        case SK::BinaryOrExpression:
        case SK::AndPropertyExpr:
        case SK::AndSequenceExpr: return 6;
        case SK::BinaryXorExpression:
        case SK::BinaryXnorExpression:
        case SK::IntersectSequenceExpr: return 7;
        case SK::BinaryAndExpression:
        case SK::WithinSequenceExpr: return 8;
        case SK::EqualityExpression:
        case SK::InequalityExpression:
        case SK::CaseEqualityExpression:
        case SK::CaseInequalityExpression:
        case SK::WildcardEqualityExpression:
        case SK::WildcardInequalityExpression:
        case SK::ThroughoutSequenceExpr: return 9;
        case SK::LessThanExpression:
        case SK::LessThanEqualExpression:
        case SK::GreaterThanExpression:
        case SK::GreaterThanEqualExpression:
        case SK::InsideExpression:
        case SK::ExpressionOrDist: return 10;
        case SK::LogicalShiftLeftExpression:
        case SK::LogicalShiftRightExpression:
        case SK::ArithmeticShiftLeftExpression:
        case SK::ArithmeticShiftRightExpression: return 11;
        case SK::AddExpression:
        case SK::SubtractExpression: return 12;
        case SK::MultiplyExpression:
        case SK::DivideExpression:
        case SK::ModExpression: return 13;
        case SK::PowerExpression: return 14;
        case SK::UnaryPlusExpression:
        case SK::UnaryMinusExpression:
        case SK::UnaryLogicalNotExpression:
        case SK::UnaryBitwiseNotExpression:
        case SK::UnaryBitwiseAndExpression:
        case SK::UnaryBitwiseNandExpression:
        case SK::UnaryBitwiseOrExpression:
        case SK::UnaryBitwiseNorExpression:
        case SK::UnaryBitwiseXorExpression:
        case SK::UnaryBitwiseXnorExpression:
        case SK::UnaryPreincrementExpression:
        case SK::UnaryPredecrementExpression: return 15;
        default: return 0;
    }
}

bool SyntaxFacts::is_right_associative(SK kind) noexcept {
    switch (kind) {
        case SK::LogicalImplicationExpression:
        case SK::LogicalEquivalenceExpression:
        case SK::ThroughoutSequenceExpr:
        case SK::IffPropertyExpr:
        case SK::UntilPropertyExpr:
        case SK::SUntilPropertyExpr:
        case SK::UntilWithPropertyExpr:
        case SK::SUntilWithPropertyExpr:
        case SK::ImpliesPropertyExpr:
        case SK::ImplicationPropertyExpr:
        case SK::FollowedByPropertyExpr: return true;
        default: return false;
    }
}

bool SyntaxFacts::is_possible_data_type(TK kind) noexcept {
    switch (kind) {
        case TK::BitKeyword: case TK::LogicKeyword: case TK::RegKeyword:
        case TK::ByteKeyword: case TK::ShortIntKeyword: case TK::IntKeyword:
        case TK::LongIntKeyword: case TK::IntegerKeyword: case TK::TimeKeyword:
        case TK::ShortRealKeyword: case TK::RealKeyword: case TK::RealTimeKeyword:
        case TK::StringKeyword: case TK::ConstKeyword: case TK::SignedKeyword:
        case TK::UnsignedKeyword: case TK::StructKeyword: case TK::UnionKeyword:
        case TK::EnumKeyword: case TK::CHandleKeyword: case TK::VirtualKeyword:
        case TK::EventKeyword: case TK::TypeKeyword: case TK::VoidKeyword:
        case TK::Identifier: case TK::UnitSystemName: case TK::OpenBracket:
            return true;
        default: return false;
    }
}

bool SyntaxFacts::is_possible_expression(TK kind) noexcept {
    switch (kind) {
        case TK::TaggedKeyword: case TK::StringLiteral: case TK::IntegerLiteral:
        case TK::UnbasedUnsizedLiteral: case TK::IntegerBase: case TK::RealLiteral:
        case TK::TimeLiteral: case TK::NullKeyword: case TK::Dollar:
        case TK::LocalKeyword: case TK::OpenParenthesis: case TK::OpenBrace:
        case TK::OpenBracket: case TK::UnitSystemName: case TK::ThisKeyword:
        case TK::SuperKeyword: case TK::Identifier: case TK::SystemIdentifier:
        case TK::RootSystemName: case TK::Hash: case TK::DoubleHash:
        case TK::At: case TK::RepeatKeyword: case TK::TypeKeyword:
        case TK::ApostropheOpenBrace: case TK::NewKeyword: case TK::DoubleColon:
        case TK::Question: case TK::MatchesKeyword: case TK::TripleAnd:
        case TK::InsideKeyword: case TK::DistKeyword:
            return true;
        default:
            return is_possible_data_type(kind) ||
                   get_unary_prefix_expression(kind) != SK::Unknown ||
                   get_binary_expression(kind) != SK::Unknown;
    }
}

bool SyntaxFacts::is_possible_statement(TK kind) noexcept {
    switch (kind) {
        case TK::Identifier: case TK::SystemIdentifier: case TK::ThisKeyword:
        case TK::SuperKeyword: case TK::UnitSystemName: case TK::RootSystemName:
        case TK::OpenBrace: case TK::ApostropheOpenBrace: case TK::AssignKeyword:
        case TK::DeassignKeyword: case TK::ForceKeyword: case TK::ReleaseKeyword:
        case TK::UniqueKeyword: case TK::Unique0Keyword: case TK::PriorityKeyword:
        case TK::CaseKeyword: case TK::CaseXKeyword: case TK::CaseZKeyword:
        case TK::IfKeyword: case TK::DoublePlus: case TK::DoubleMinus:
        case TK::VoidKeyword: case TK::TypeKeyword: case TK::DisableKeyword:
        case TK::MinusArrow: case TK::MinusDoubleArrow: case TK::ForeverKeyword:
        case TK::RepeatKeyword: case TK::WhileKeyword: case TK::ForKeyword:
        case TK::DoKeyword: case TK::ForeachKeyword: case TK::ReturnKeyword:
        case TK::BreakKeyword: case TK::ContinueKeyword: case TK::ForkKeyword:
        case TK::Hash: case TK::DoubleHash: case TK::At: case TK::BeginKeyword:
        case TK::WaitKeyword: case TK::WaitOrderKeyword: case TK::AssertKeyword:
        case TK::AssumeKeyword: case TK::CoverKeyword: case TK::RestrictKeyword:
        case TK::RandSequenceKeyword: case TK::RandCaseKeyword: case TK::ExpectKeyword:
        case TK::OpenParenthesis: case TK::Semicolon:
            return true;
        default: return false;
    }
}

SK SyntaxFacts::get_integer_type(TK kind) noexcept {
    switch (kind) {
        case TK::BitKeyword: return SK::BitType;
        case TK::LogicKeyword: return SK::LogicType;
        case TK::RegKeyword: return SK::RegType;
        case TK::ByteKeyword: return SK::ByteType;
        case TK::ShortIntKeyword: return SK::ShortIntType;
        case TK::IntKeyword: return SK::IntType;
        case TK::LongIntKeyword: return SK::LongIntType;
        case TK::IntegerKeyword: return SK::IntegerType;
        case TK::TimeKeyword: return SK::TimeType;
        default: return SK::Unknown;
    }
}

SK SyntaxFacts::get_keyword_type(TK kind) noexcept {
    switch (kind) {
        case TK::ShortRealKeyword: return SK::ShortRealType;
        case TK::RealKeyword: return SK::RealType;
        case TK::RealTimeKeyword: return SK::RealTimeType;
        case TK::StringKeyword: return SK::StringType;
        case TK::CHandleKeyword: return SK::CHandleType;
        case TK::EventKeyword: return SK::EventType;
        case TK::VoidKeyword: return SK::VoidType;
        default: return SK::Unknown;
    }
}

SK SyntaxFacts::get_procedural_block_kind(TK kind) noexcept {
    switch (kind) {
        case TK::InitialKeyword: return SK::InitialBlock;
        case TK::FinalKeyword: return SK::FinalBlock;
        case TK::AlwaysKeyword: return SK::AlwaysBlock;
        case TK::AlwaysCombKeyword: return SK::AlwaysCombBlock;
        case TK::AlwaysFFKeyword: return SK::AlwaysFFBlock;
        case TK::AlwaysLatchKeyword: return SK::AlwaysLatchBlock;
        default: return SK::Unknown;
    }
}

SK SyntaxFacts::get_module_header_kind(TK kind) noexcept {
    switch (kind) {
        case TK::ModuleKeyword:
        case TK::MacromoduleKeyword: return SK::ModuleHeader;
        case TK::ProgramKeyword: return SK::ProgramHeader;
        case TK::InterfaceKeyword: return SK::InterfaceHeader;
        case TK::PackageKeyword: return SK::PackageHeader;
        default: return SK::Unknown;
    }
}

SK SyntaxFacts::get_module_declaration_kind(TK kind) noexcept {
    switch (kind) {
        case TK::ModuleKeyword:
        case TK::MacromoduleKeyword: return SK::ModuleDeclaration;
        case TK::ProgramKeyword: return SK::ProgramDeclaration;
        case TK::InterfaceKeyword: return SK::InterfaceDeclaration;
        case TK::PackageKeyword: return SK::PackageDeclaration;
        default: return SK::Unknown;
    }
}

TK SyntaxFacts::get_module_end_kind(TK kind) noexcept {
    switch (kind) {
        case TK::ModuleKeyword:
        case TK::MacromoduleKeyword: return TK::EndModuleKeyword;
        case TK::ProgramKeyword: return TK::EndProgramKeyword;
        case TK::InterfaceKeyword: return TK::EndInterfaceKeyword;
        case TK::PackageKeyword: return TK::EndPackageKeyword;
        default: return TK::Unknown;
    }
}

bool SyntaxFacts::is_net_type(TK kind) noexcept {
    switch (kind) {
        case TK::Supply0Keyword: case TK::Supply1Keyword: case TK::TriKeyword:
        case TK::TriAndKeyword: case TK::TriOrKeyword: case TK::TriRegKeyword:
        case TK::Tri0Keyword: case TK::Tri1Keyword: case TK::UWireKeyword:
        case TK::WireKeyword: case TK::WAndKeyword: case TK::WOrKeyword:
        case TK::InterconnectKeyword: return true;
        default: return false;
    }
}

bool SyntaxFacts::is_port_direction(TK kind) noexcept {
    switch (kind) {
        case TK::InputKeyword: case TK::OutputKeyword:
        case TK::InOutKeyword: case TK::RefKeyword: return true;
        default: return false;
    }
}

bool SyntaxFacts::is_possible_modport_port(TK kind) noexcept {
    switch (kind) {
        case TK::OpenParenthesis: case TK::InputKeyword: case TK::OutputKeyword:
        case TK::InOutKeyword: case TK::RefKeyword: case TK::ClockingKeyword:
        case TK::ImportKeyword: case TK::ExportKeyword: case TK::Comma: return true;
        default: return false;
    }
}

bool SyntaxFacts::is_possible_vector_digit(TK kind) noexcept {
    switch (kind) {
        case TK::IntegerLiteral: case TK::Question:
        case TK::RealLiteral: case TK::Identifier: return true;
        default: return false;
    }
}

bool SyntaxFacts::is_end_keyword(TK kind) noexcept {
    switch (kind) {
        case TK::EndKeyword: case TK::EndCaseKeyword: case TK::EndCheckerKeyword:
        case TK::EndClassKeyword: case TK::EndClockingKeyword: case TK::EndConfigKeyword:
        case TK::EndFunctionKeyword: case TK::EndGenerateKeyword: case TK::EndGroupKeyword:
        case TK::EndInterfaceKeyword: case TK::EndModuleKeyword: case TK::EndPackageKeyword:
        case TK::EndPrimitiveKeyword: case TK::EndProgramKeyword: case TK::EndPropertyKeyword:
        case TK::EndSpecifyKeyword: case TK::EndSequenceKeyword: case TK::EndTableKeyword:
        case TK::EndTaskKeyword: case TK::JoinAnyKeyword: case TK::JoinKeyword:
        case TK::JoinNoneKeyword: return true;
        default: return false;
    }
}

bool SyntaxFacts::is_declaration_modifier(TK kind) noexcept {
    switch (kind) {
        case TK::ConstKeyword: case TK::VarKeyword:
        case TK::StaticKeyword: case TK::AutomaticKeyword: return true;
        default: return false;
    }
}

bool SyntaxFacts::is_lifetime_modifier(TK kind) noexcept {
    return kind == TK::StaticKeyword || kind == TK::AutomaticKeyword;
}

bool SyntaxFacts::is_member_qualifier(TK kind) noexcept {
    switch (kind) {
        case TK::ConstKeyword: case TK::RandKeyword: case TK::RandCKeyword:
        case TK::PureKeyword: case TK::VirtualKeyword: case TK::ExternKeyword:
        case TK::StaticKeyword: case TK::LocalKeyword: case TK::ProtectedKeyword: return true;
        default: return false;
    }
}

bool SyntaxFacts::is_drive_strength(TK kind) noexcept {
    switch (kind) {
        case TK::Supply0Keyword: case TK::Strong0Keyword: case TK::Pull0Keyword:
        case TK::Weak0Keyword: case TK::HighZ0Keyword: case TK::Supply1Keyword:
        case TK::Strong1Keyword: case TK::Pull1Keyword: case TK::Weak1Keyword:
        case TK::HighZ1Keyword: return true;
        default: return false;
    }
}

bool SyntaxFacts::is_charge_strength(TK kind) noexcept {
    return kind == TK::SmallKeyword || kind == TK::MediumKeyword || kind == TK::LargeKeyword;
}

bool SyntaxFacts::is_gate_type(TK kind) noexcept {
    switch (kind) {
        case TK::CmosKeyword: case TK::RcmosKeyword: case TK::NmosKeyword:
        case TK::PmosKeyword: case TK::RnmosKeyword: case TK::RpmosKeyword:
        case TK::BufIf0Keyword: case TK::BufIf1Keyword: case TK::NotIf0Keyword:
        case TK::NotIf1Keyword: case TK::AndKeyword: case TK::NandKeyword:
        case TK::OrKeyword: case TK::NorKeyword: case TK::XorKeyword:
        case TK::XnorKeyword: case TK::BufKeyword: case TK::NotKeyword:
        case TK::TranIf0Keyword: case TK::TranIf1Keyword: case TK::RtranIf0Keyword:
        case TK::RtranIf1Keyword: case TK::TranKeyword: case TK::RtranKeyword:
        case TK::PullDownKeyword: case TK::PullUpKeyword: return true;
        default: return false;
    }
}

bool SyntaxFacts::is_possible_delay_or_event_control(TK kind) noexcept {
    return kind == TK::Hash || kind == TK::DoubleHash || kind == TK::At || kind == TK::RepeatKeyword;
}

bool SyntaxFacts::is_possible_pattern(TK kind) noexcept {
    if (kind == TK::Dot || kind == TK::ApostropheOpenBrace) return true;
    if (kind == TK::TripleAnd) return false;
    return is_possible_expression(kind);
}

bool SyntaxFacts::is_assignment_operator(SK kind) noexcept {
    switch (kind) {
        case SK::AssignmentExpression: case SK::AddAssignmentExpression:
        case SK::SubtractAssignmentExpression: case SK::MultiplyAssignmentExpression:
        case SK::DivideAssignmentExpression: case SK::ModAssignmentExpression:
        case SK::AndAssignmentExpression: case SK::OrAssignmentExpression:
        case SK::XorAssignmentExpression: case SK::LogicalLeftShiftAssignmentExpression:
        case SK::LogicalRightShiftAssignmentExpression:
        case SK::ArithmeticLeftShiftAssignmentExpression:
        case SK::ArithmeticRightShiftAssignmentExpression:
        case SK::NonblockingAssignmentExpression: return true;
        default: return false;
    }
}

bool SyntaxFacts::is_end_of_attribute(TK kind) noexcept {
    switch (kind) {
        case TK::Star: case TK::CloseParenthesis: case TK::Semicolon:
        case TK::PrimitiveKeyword: case TK::ProgramKeyword: case TK::InterfaceKeyword:
        case TK::PackageKeyword: case TK::CheckerKeyword: case TK::GenerateKeyword:
        case TK::ModuleKeyword: case TK::ClassKeyword: return true;
        default: return false;
    }
}

} // namespace slang::syntax
