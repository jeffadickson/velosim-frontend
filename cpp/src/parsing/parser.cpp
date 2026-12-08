#include "vfe/parsing/parser.hpp"

#include "vfe/syntax/syntax_facts.hpp"

namespace vfe::parsing {

using namespace syntax;
using namespace diagnostics;

CompilationUnitSyntax* Parser::parse_compilation_unit() {
    std::vector<MemberSyntax*> members;
    while (!base_.is_at_end()) {
        if (auto* member = parse_member()) {
            members.push_back(member);
        } else {
            base_.add_diag(DiagCode::ExpectedMember, base_.peek().location);
            base_.skip_token();
        }
    }

    Token eof = base_.consume_eof();
    meta_.eof_token = eof;
    meta_.default_net_type = base_.preprocessor().default_net_type();
    meta_.unconnected_drive = base_.preprocessor().unconnected_drive();
    meta_.default_time_scale = base_.preprocessor().default_time_scale();

    return make<CompilationUnitSyntax>(make_list(members), eof);
}

SyntaxList<AttributeInstanceSyntax> Parser::parse_attributes() {
    if (base_.peek_kind() != TokenKind::OpenParenthesis || base_.peek_kind_at(1) != TokenKind::Star)
        return SyntaxList<AttributeInstanceSyntax>::empty_list();

    std::vector<AttributeInstanceSyntax*> list;
    while (base_.peek_kind() == TokenKind::OpenParenthesis && base_.peek_kind_at(1) == TokenKind::Star) {
        Token open_paren = base_.consume();
        Token open_star = base_.consume();
        std::vector<SyntaxElement<AttributeSpecSyntax>> specs;
        while (true) {
            auto k = base_.peek_kind();
            if (k == TokenKind::EndOfFile || SyntaxFacts::is_end_of_attribute(k)) break;
            Token name = base_.expect(TokenKind::Identifier);
            EqualsValueClauseSyntax* val = base_.peek_kind() == TokenKind::Equals ? parse_equals_value_clause() : nullptr;
            specs.emplace_back(make<AttributeSpecSyntax>(name, val));
            if (auto comma = base_.consume_if(TokenKind::Comma)) specs.emplace_back(*comma);
            else break;
        }
        Token close_star = base_.expect(TokenKind::Star);
        Token close_paren = base_.expect(TokenKind::CloseParenthesis);
        list.push_back(make<AttributeInstanceSyntax>(open_paren, open_star, make_sep_list(specs), close_star, close_paren));
    }
    return make_list(list);
}

EqualsValueClauseSyntax* Parser::parse_equals_value_clause(bool allow_min_typ_max) {
    Token eq = base_.expect(TokenKind::Equals);
    auto* expr = allow_min_typ_max ? parse_min_typ_max_expression() : parse_expression();
    return make<EqualsValueClauseSyntax>(eq, expr);
}

NamedBlockClauseSyntax* Parser::parse_named_block_clause() {
    if (base_.peek_kind() != TokenKind::Colon) return nullptr;
    Token colon = base_.consume();
    Token name = base_.peek_kind() == TokenKind::NewKeyword
        ? base_.consume()
        : base_.expect(TokenKind::Identifier);
    return make<NamedBlockClauseSyntax>(colon, name);
}

NamedLabelSyntax* Parser::parse_named_label() {
    if (base_.peek_kind() != TokenKind::Identifier || base_.peek_kind_at(1) != TokenKind::Colon)
        return nullptr;
    Token name = base_.consume();
    Token colon = base_.consume();
    return make<NamedLabelSyntax>(name, colon);
}

DeclaratorSyntax* Parser::parse_declarator(bool allow_min_typ_max) {
    Token name = base_.expect(TokenKind::Identifier);
    auto dims = parse_variable_dimensions();
    EqualsValueClauseSyntax* init = base_.peek_kind() == TokenKind::Equals ? parse_equals_value_clause(allow_min_typ_max) : nullptr;
    return make<DeclaratorSyntax>(name, dims, init);
}

SeparatedSyntaxList<DeclaratorSyntax> Parser::parse_declarators(bool allow_min_typ_max) {
    auto* first = parse_declarator(allow_min_typ_max);
    if (base_.peek_kind() != TokenKind::Comma)
        return make_single_sep_list(first);
    std::vector<SyntaxElement<DeclaratorSyntax>> list;
    list.reserve(4);
    list.emplace_back(first);
    while (auto comma = base_.consume_if(TokenKind::Comma)) {
        list.emplace_back(*comma);
        list.emplace_back(parse_declarator(allow_min_typ_max));
    }
    return make_sep_list(list);
}

SyntaxList<VariableDimensionSyntax> Parser::parse_variable_dimensions() {
    if (base_.peek_kind() != TokenKind::OpenBracket)
        return SyntaxList<VariableDimensionSyntax>::empty_list();
    auto* first = parse_variable_dimension();
    if (base_.peek_kind() != TokenKind::OpenBracket)
        return make_single_list(first);
    std::vector<VariableDimensionSyntax*> dims;
    dims.reserve(4);
    dims.push_back(first);
    while (base_.peek_kind() == TokenKind::OpenBracket)
        dims.push_back(parse_variable_dimension());
    return make_list(dims);
}

VariableDimensionSyntax* Parser::parse_variable_dimension() {
    Token ob = base_.expect(TokenKind::OpenBracket);
    DimensionSpecifierSyntax* spec = base_.peek_kind() == TokenKind::CloseBracket ? nullptr : parse_dimension_specifier();
    Token cb = base_.expect(TokenKind::CloseBracket);
    return make<VariableDimensionSyntax>(ob, spec, cb);
}

DimensionSpecifierSyntax* Parser::parse_dimension_specifier() {
    switch (base_.peek_kind()) {
        case TokenKind::Star:
            return make<WildcardDimensionSpecifierSyntax>(base_.consume());
        case TokenKind::Dollar:
            if (base_.peek_kind_at(1) == TokenKind::CloseBracket || base_.peek_kind_at(1) == TokenKind::Colon) {
                Token dollar = base_.consume();
                ColonExpressionClauseSyntax* max_size = nullptr;
                if (base_.peek_kind() == TokenKind::Colon) {
                    Token col = base_.consume();
                    max_size = make<ColonExpressionClauseSyntax>(col, parse_expression());
                }
                return make<QueueDimensionSpecifierSyntax>(dollar, max_size);
            }
            break;
        default:
            break;
    }
    if (is_associative_dimension_type())
        return make<RangeDimensionSpecifierSyntax>(make<BitSelectSyntax>(parse_data_type(false)));
    return make<RangeDimensionSpecifierSyntax>(parse_selector());
}

bool Parser::is_associative_dimension_type() {
    auto k = base_.peek_kind();
    if (k == TokenKind::Identifier) return false;
    return SyntaxFacts::is_possible_data_type(k) &&
           k != TokenKind::OpenBracket && k != TokenKind::UnitSystemName;
}

ElementSelectSyntax* Parser::parse_element_select() {
    Token ob = base_.expect(TokenKind::OpenBracket);
    SelectorSyntax* sel = base_.peek_kind() == TokenKind::CloseBracket ? nullptr : parse_selector();
    Token cb = base_.expect(TokenKind::CloseBracket);
    return make<ElementSelectSyntax>(ob, sel, cb);
}

SelectorSyntax* Parser::parse_selector() {
    auto* expr = parse_expression();
    SyntaxKind rk = SyntaxKind::Unknown;
    switch (base_.peek_kind()) {
        case TokenKind::Colon: rk = SyntaxKind::SimpleRangeSelect; break;
        case TokenKind::PlusColon: rk = SyntaxKind::AscendingRangeSelect; break;
        case TokenKind::MinusColon: rk = SyntaxKind::DescendingRangeSelect; break;
        default: break;
    }
    if (rk != SyntaxKind::Unknown) {
        Token range = base_.consume();
        auto* right = parse_expression();
        return make<RangeSelectSyntax>(rk, expr, range, right);
    }
    return make<BitSelectSyntax>(expr);
}

NameSyntax* Parser::parse_name(NameOptions opts) {
    auto* left = parse_name_primary(opts);
    while (true) {
        auto k = base_.peek_kind();
        if (k == TokenKind::DoubleColon) {
            if (opts == NameOptions::NoClassScope) break;
            Token sep = base_.consume();
            auto* right = parse_name_primary(opts);
            left = make<ScopedNameSyntax>(left, sep, right);
        } else if (k == TokenKind::Dot &&
                   opts != NameOptions::IsType && opts != NameOptions::ExpectingExpression) {
            Token sep = base_.consume();
            auto* right = parse_name_primary(opts);
            left = make<ScopedNameSyntax>(left, sep, right);
        } else {
            break;
        }
    }
    return left;
}

NameSyntax* Parser::parse_name_primary(NameOptions opts) {
    auto kind = base_.peek_kind();
    auto kw_kind = SyntaxFacts::get_keyword_name_expression(kind);
    if (kw_kind != SyntaxKind::Unknown)
        return make<KeywordNameSyntax>(kw_kind, base_.consume());

    if (kind == TokenKind::SystemIdentifier)
        return make<SystemNameSyntax>(base_.consume());

    if (kind == TokenKind::Identifier) {
        Token id = base_.consume();
        if (base_.peek_kind() == TokenKind::Hash &&
            base_.peek_kind_at(1) == TokenKind::OpenParenthesis &&
            (opts == NameOptions::IsType || is_class_specialization_ahead())) {
            return make<ClassNameSyntax>(id, parse_parameter_value_assignment());
        }

        auto is_select_ahead = [&]() {
            if (base_.peek_kind() != TokenKind::OpenBracket) return false;
            auto k1 = base_.peek_kind_at(1);
            if (k1 == TokenKind::Star || k1 == TokenKind::MinusArrow || k1 == TokenKind::Equals)
                return false;
            if (k1 == TokenKind::Plus && base_.peek_kind_at(2) == TokenKind::CloseBracket)
                return false;
            if (opts == NameOptions::Foreach && is_final_foreach_bracket())
                return false;
            return true;
        };

        if (opts != NameOptions::IsType && is_select_ahead()) {
            auto* first = parse_element_select();
            if (!is_select_ahead())
                return make<IdentifierSelectNameSyntax>(id, make_single_list(first));
            std::vector<ElementSelectSyntax*> sels;
            sels.reserve(4);
            sels.push_back(first);
            while (is_select_ahead())
                sels.push_back(parse_element_select());
            return make<IdentifierSelectNameSyntax>(id, make_list(sels));
        }
        return make<IdentifierNameSyntax>(id);
    }

    return make<IdentifierNameSyntax>(base_.expect(TokenKind::Identifier));
}

bool Parser::is_class_specialization_ahead() {
    if (base_.peek_kind() != TokenKind::Hash || base_.peek_kind_at(1) != TokenKind::OpenParenthesis)
        return false;
    auto after = scan_balanced_parens(1);
    return after && base_.peek_kind_at(*after) == TokenKind::DoubleColon;
}

bool Parser::is_final_foreach_bracket() {
    if (base_.peek_kind() != TokenKind::OpenBracket) return false;
    size_t idx = 1;
    int depth = 1;
    while (depth > 0) {
        switch (base_.peek_kind_at(idx++)) {
            case TokenKind::EndOfFile: return false;
            case TokenKind::OpenBracket: depth++; break;
            case TokenKind::CloseBracket: depth--; break;
            default: break;
        }
    }
    return base_.peek_kind_at(idx) == TokenKind::CloseParenthesis;
}

ParameterValueAssignmentSyntax* Parser::parse_parameter_value_assignment() {
    Token hash = base_.expect(TokenKind::Hash);
    Token open_paren = base_.expect(TokenKind::OpenParenthesis);
    std::vector<SyntaxElement<ParamAssignmentSyntax>> parameters;
    if (base_.peek_kind() != TokenKind::CloseParenthesis) {
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
            if (base_.peek_kind() == TokenKind::Dot) {
                Token dot = base_.consume();
                Token name = base_.expect(TokenKind::Identifier);
                Token op = base_.expect(TokenKind::OpenParenthesis);
                ExpressionSyntax* expr = base_.peek_kind() == TokenKind::CloseParenthesis ? nullptr : parse_param_value_expr();
                Token cp = base_.expect(TokenKind::CloseParenthesis);
                parameters.emplace_back(make<NamedParamAssignmentSyntax>(dot, name, op, expr, cp));
            } else {
                parameters.emplace_back(make<OrderedParamAssignmentSyntax>(parse_param_value_expr()));
            }
            if (auto comma = base_.consume_if(TokenKind::Comma)) parameters.emplace_back(*comma);
            else break;
        }
    }
    Token close_paren = base_.expect(TokenKind::CloseParenthesis);
    return make<ParameterValueAssignmentSyntax>(hash, open_paren, make_sep_list(parameters), close_paren);
}

ExpressionSyntax* Parser::parse_param_value_expr() {
    if (is_explicit_data_type_arg())
        return parse_data_type(false);
    ExprOptions opts;
    opts.allow_min_typ_max = true;
    return parse_sub_expression(opts, 0);
}

bool Parser::is_explicit_data_type_arg() {
    auto k = base_.peek_kind();
    if (SyntaxFacts::get_integer_type(k) != SyntaxKind::Unknown ||
        SyntaxFacts::get_keyword_type(k) != SyntaxKind::Unknown ||
        k == TokenKind::StructKeyword || k == TokenKind::UnionKeyword ||
        k == TokenKind::EnumKeyword || k == TokenKind::VirtualKeyword) {
        return base_.peek_kind_at(1) != TokenKind::Apostrophe;
    }
    if (k == TokenKind::Identifier || k == TokenKind::UnitSystemName || k == TokenKind::LocalKeyword) {
        if (auto after = scan_qualified_name(0)) {
            if (*after > 0 && base_.peek_kind_at(*after - 1) == TokenKind::CloseParenthesis) {
                auto next = base_.peek_kind_at(*after);
                if (next == TokenKind::Comma || next == TokenKind::CloseParenthesis ||
                    next == TokenKind::OpenBracket)
                    return true;
            }
        }
    }
    return false;
}

DataTypeSyntax* Parser::parse_data_type(bool allow_implicit) {
    auto kind = base_.peek_kind();

    auto int_kind = SyntaxFacts::get_integer_type(kind);
    if (int_kind != SyntaxKind::Unknown) {
        Token kw = base_.consume();
        Token signing = consume_signing();
        auto dims = parse_variable_dimensions();
        return make<IntegerTypeSyntax>(int_kind, kw, signing, dims);
    }

    SyntaxKind kw_type = SyntaxKind::Unknown;
    if (kind == TokenKind::UntypedKeyword) kw_type = SyntaxKind::Untyped;
    else if (kind == TokenKind::PropertyKeyword) kw_type = SyntaxKind::PropertyType;
    else if (kind == TokenKind::SequenceKeyword) kw_type = SyntaxKind::SequenceType;
    else kw_type = SyntaxFacts::get_keyword_type(kind);
    if (kw_type != SyntaxKind::Unknown)
        return make<KeywordTypeSyntax>(kw_type, base_.consume());

    switch (kind) {
        case TokenKind::StructKeyword:
        case TokenKind::UnionKeyword:
            return parse_struct_union_type();
        case TokenKind::EnumKeyword:
            return parse_enum_type();
        case TokenKind::VirtualKeyword:
            return parse_virtual_interface_type();
        case TokenKind::TypeKeyword:
            return parse_type_reference();
        case TokenKind::SignedKeyword:
        case TokenKind::UnsignedKeyword:
        case TokenKind::OpenBracket: {
            Token signing = consume_signing();
            auto dims = parse_variable_dimensions();
            return make<ImplicitTypeSyntax>(signing, dims, Token::empty());
        }
        case TokenKind::Identifier:
        case TokenKind::UnitSystemName:
        case TokenKind::LocalKeyword: {
            NameSyntax* name = parse_name(NameOptions::IsType);
            auto can_consume_packed_dim = [&]() {
                if (base_.peek_kind() != TokenKind::OpenBracket) return false;
                auto k1 = base_.peek_kind_at(1);
                return k1 != TokenKind::Star && k1 != TokenKind::MinusArrow && k1 != TokenKind::Equals;
            };
            if (can_consume_packed_dim()) {
                if (name->kind == SyntaxKind::IdentifierName) {
                    std::vector<ElementSelectSyntax*> sels;
                    while (can_consume_packed_dim())
                        sels.push_back(parse_element_select());
                    auto* id = static_cast<IdentifierNameSyntax*>(name);
                    name = make<IdentifierSelectNameSyntax>(id->identifier, make_list(sels));
                } else if (name->kind == SyntaxKind::ScopedName) {
                    auto* sn = static_cast<ScopedNameSyntax*>(name);
                    if (sn->right && sn->right->kind == SyntaxKind::IdentifierName) {
                        std::vector<ElementSelectSyntax*> sels;
                        while (can_consume_packed_dim())
                            sels.push_back(parse_element_select());
                        auto* id = static_cast<IdentifierNameSyntax*>(sn->right);
                        auto* sel_right = make<IdentifierSelectNameSyntax>(id->identifier, make_list(sels));
                        name = make<ScopedNameSyntax>(sn->left, sn->separator, sel_right);
                    }
                }
            }
            return make<NamedTypeSyntax>(name);
        }
        default:
            if (allow_implicit)
                return make<ImplicitTypeSyntax>(Token::empty(), SyntaxList<VariableDimensionSyntax>::empty_list(), Token::empty());
            return make<NamedTypeSyntax>(parse_name(NameOptions::IsType));
    }
}

Token Parser::consume_signing() {
    auto k = base_.peek_kind();
    return (k == TokenKind::SignedKeyword || k == TokenKind::UnsignedKeyword) ? base_.consume() : Token::empty();
}

StructUnionTypeSyntax* Parser::parse_struct_union_type() {
    Token kw = base_.consume();
    auto kind = kw.kind == TokenKind::StructKeyword ? SyntaxKind::StructType : SyntaxKind::UnionType;
    Token tagged_or_soft = (base_.peek_kind() == TokenKind::TaggedKeyword || base_.peek_kind() == TokenKind::SoftKeyword)
        ? base_.consume() : Token::empty();
    Token packed = base_.consume_if_or_empty(TokenKind::PackedKeyword);
    Token signing = consume_signing();
    Token ob = base_.expect(TokenKind::OpenBrace);
    std::vector<StructUnionMemberSyntax*> members;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseBrace) {
        uint64_t before = base_.consumed_count();
        auto attrs = parse_attributes();
        Token rand = (base_.peek_kind() == TokenKind::RandKeyword || base_.peek_kind() == TokenKind::RandCKeyword)
            ? base_.consume() : Token::empty();
        auto* dt = parse_data_type(false);
        auto decls = parse_declarators();
        Token semi = base_.expect(TokenKind::Semicolon);
        members.push_back(make<StructUnionMemberSyntax>(attrs, rand, dt, decls, semi));
        if (base_.consumed_count() == before) base_.skip_token();
    }
    Token cb = base_.expect(TokenKind::CloseBrace);
    auto dims = parse_variable_dimensions();
    return make<StructUnionTypeSyntax>(kind, kw, tagged_or_soft, packed, signing, ob, make_list(members), cb, dims);
}

EnumTypeSyntax* Parser::parse_enum_type() {
    Token kw = base_.consume();
    DataTypeSyntax* base_type = base_.peek_kind() != TokenKind::OpenBrace ? parse_data_type(false) : nullptr;
    Token ob = base_.expect(TokenKind::OpenBrace);
    std::vector<SyntaxElement<DeclaratorSyntax>> members;
    if (base_.peek_kind() != TokenKind::CloseBrace) {
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseBrace) {
            members.emplace_back(parse_declarator());
            if (auto comma = base_.consume_if(TokenKind::Comma)) members.emplace_back(*comma);
            else break;
        }
    }
    Token cb = base_.expect(TokenKind::CloseBrace);
    auto dims = parse_variable_dimensions();
    return make<EnumTypeSyntax>(kw, base_type, ob, make_sep_list(members), cb, dims);
}

VirtualInterfaceTypeSyntax* Parser::parse_virtual_interface_type() {
    Token vkw = base_.expect(TokenKind::VirtualKeyword);
    Token ikw = base_.consume_if_or_empty(TokenKind::InterfaceKeyword);
    Token name = base_.expect(TokenKind::Identifier);
    auto* params = base_.peek_kind() == TokenKind::Hash ? parse_parameter_value_assignment() : nullptr;
    auto* modport = parse_dot_member_clause();
    return make<VirtualInterfaceTypeSyntax>(vkw, ikw, name, params, modport);
}

TypeReferenceSyntax* Parser::parse_type_reference() {
    Token tkw = base_.expect(TokenKind::TypeKeyword);
    Token op = base_.expect(TokenKind::OpenParenthesis);
    ExpressionSyntax* expr = is_explicit_data_type_arg()
        ? static_cast<ExpressionSyntax*>(parse_data_type(false))
        : parse_expression();
    Token cp = base_.expect(TokenKind::CloseParenthesis);
    return make<TypeReferenceSyntax>(tkw, op, expr, cp);
}

DriveStrengthSyntax* Parser::parse_drive_strength() {
    if (base_.peek_kind() == TokenKind::OpenParenthesis &&
        SyntaxFacts::is_drive_strength(base_.peek_kind_at(1)) &&
        base_.peek_kind_at(2) == TokenKind::Comma) {
        Token op = base_.consume();
        Token s0 = base_.consume();
        Token comma = base_.consume();
        Token s1 = base_.consume();
        Token cp = base_.expect(TokenKind::CloseParenthesis);
        return make<DriveStrengthSyntax>(op, s0, comma, s1, cp);
    }
    return nullptr;
}

NetStrengthSyntax* Parser::parse_net_strength() {
    if (base_.peek_kind() != TokenKind::OpenParenthesis) return nullptr;
    auto next = base_.peek_kind_at(1);
    if (SyntaxFacts::is_charge_strength(next)) {
        Token op = base_.consume();
        Token st = base_.consume();
        Token cp = base_.expect(TokenKind::CloseParenthesis);
        return make<ChargeStrengthSyntax>(op, st, cp);
    }
    if (SyntaxFacts::is_drive_strength(next)) {
        if (base_.peek_kind_at(2) == TokenKind::Comma) return parse_drive_strength();
        Token op = base_.consume();
        Token st = base_.consume();
        Token cp = base_.expect(TokenKind::CloseParenthesis);
        return make<PullStrengthSyntax>(op, st, cp);
    }
    return nullptr;
}

TimingControlSyntax* Parser::parse_delay3() {
    if (base_.peek_kind() != TokenKind::Hash) return nullptr;
    Token hash = base_.consume();
    if (base_.peek_kind() == TokenKind::OneStep)
        return make<OneStepDelaySyntax>(hash, base_.consume());

    if (base_.peek_kind() == TokenKind::OpenParenthesis) {
        Token op = base_.consume();
        ExprOptions mtm;
        mtm.allow_min_typ_max = true;
        auto* d1 = parse_sub_expression(mtm, 0);
        if (base_.peek_kind() == TokenKind::Comma) {
            Token c1 = base_.consume();
            auto* d2 = parse_sub_expression(mtm, 0);
            Token c2 = Token::empty();
            ExpressionSyntax* d3 = nullptr;
            if (base_.peek_kind() == TokenKind::Comma) {
                c2 = base_.consume();
                d3 = parse_sub_expression(mtm, 0);
            }
            Token cp = base_.expect(TokenKind::CloseParenthesis);
            return make<Delay3Syntax>(hash, op, d1, c1, d2, c2, d3, cp);
        }
        Token cp = base_.expect(TokenKind::CloseParenthesis);
        return make<DelaySyntax>(SyntaxKind::DelayControl, hash, make<ParenthesizedExpressionSyntax>(op, d1, cp));
    }

    return make<DelaySyntax>(SyntaxKind::DelayControl, hash, parse_delay_value());
}

ExpressionSyntax* Parser::parse_delay_value() {
    switch (base_.peek_kind()) {
        case TokenKind::IntegerLiteral:
        case TokenKind::RealLiteral:
        case TokenKind::TimeLiteral:
        case TokenKind::UnbasedUnsizedLiteral:
            return make_literal(base_.consume());
        case TokenKind::OneStep:
            return make<LiteralExpressionSyntax>(SyntaxKind::TimeLiteralExpression, base_.consume());
        case TokenKind::OpenParenthesis: {
            Token op = base_.consume();
            ExprOptions mtm;
            mtm.allow_min_typ_max = true;
            auto* inner = parse_sub_expression(mtm, 0);
            Token cp = base_.expect(TokenKind::CloseParenthesis);
            return make<ParenthesizedExpressionSyntax>(op, inner, cp);
        }
        default:
            return parse_name();
    }
}

LiteralExpressionSyntax* Parser::make_literal(const Token& tok) {
    return make<LiteralExpressionSyntax>(SyntaxFacts::get_literal_expression(tok.kind), tok);
}

std::optional<size_t> Parser::scan_qualified_name(size_t idx) {
    auto k = base_.peek_kind_at(idx);
    if (k != TokenKind::Identifier && k != TokenKind::UnitSystemName && k != TokenKind::LocalKeyword)
        return std::nullopt;
    idx++;
    while (true) {
        if (base_.peek_kind_at(idx) == TokenKind::Hash &&
            base_.peek_kind_at(idx + 1) == TokenKind::OpenParenthesis) {
            auto after = scan_balanced_parens(idx + 1);
            if (!after) return std::nullopt;
            idx = *after;
        }
        if (base_.peek_kind_at(idx) == TokenKind::DoubleColon) {
            idx++;
            if (base_.peek_kind_at(idx) != TokenKind::Identifier) return std::nullopt;
            idx++;
        } else {
            break;
        }
    }
    return idx;
}

std::optional<size_t> Parser::scan_balanced_parens(size_t idx) {
    if (base_.peek_kind_at(idx) != TokenKind::OpenParenthesis) return std::nullopt;
    idx++;
    int depth = 1;
    while (depth > 0) {
        switch (base_.peek_kind_at(idx++)) {
            case TokenKind::EndOfFile: return std::nullopt;
            case TokenKind::OpenParenthesis: depth++; break;
            case TokenKind::CloseParenthesis: depth--; break;
            default: break;
        }
    }
    return idx;
}

size_t Parser::scan_dimensions(size_t idx) {
    while (base_.peek_kind_at(idx) == TokenKind::OpenBracket) {
        idx++;
        int depth = 1;
        while (depth > 0) {
            switch (base_.peek_kind_at(idx++)) {
                case TokenKind::EndOfFile: return idx;
                case TokenKind::OpenBracket: depth++; break;
                case TokenKind::CloseBracket: depth--; break;
                default: break;
            }
        }
    }
    return idx;
}

bool Parser::is_hierarchy_instantiation(size_t start_idx) {
    size_t idx = start_idx;
    if (base_.peek_kind_at(idx) != TokenKind::Identifier) return false;
    idx++;

    if (base_.peek_kind_at(idx) == TokenKind::Hash) {
        auto after_hash = base_.peek_kind_at(idx + 1);
        if (after_hash == TokenKind::OpenParenthesis) {
            auto after = scan_balanced_parens(idx + 1);
            if (!after) return false;
            idx = *after;
            if (base_.peek_kind_at(idx) == TokenKind::DoubleColon) return false;
        } else if (after_hash == TokenKind::IntegerLiteral || after_hash == TokenKind::RealLiteral ||
                   after_hash == TokenKind::TimeLiteral || after_hash == TokenKind::Identifier) {
            idx += 2;
        } else {
            return false;
        }
    }

    if (base_.peek_kind_at(idx) != TokenKind::Identifier) return false;
    idx = scan_dimensions(idx + 1);
    return base_.peek_kind_at(idx) == TokenKind::OpenParenthesis;
}

bool Parser::is_scoped_checker_instantiation(size_t start_idx) {
    auto k = base_.peek_kind_at(start_idx);
    if (k != TokenKind::Identifier && k != TokenKind::UnitSystemName) return false;
    auto after_q = scan_qualified_name(start_idx);
    if (!after_q) return false;
    // Must have at least one '::' scope separator
    bool has_scope = false;
    for (size_t i = start_idx; i < *after_q; ++i) {
        if (base_.peek_kind_at(i) == TokenKind::DoubleColon) {
            has_scope = true;
            break;
        }
    }
    if (!has_scope) return false;
    size_t idx = *after_q;
    if (base_.peek_kind_at(idx) == TokenKind::Hash &&
        base_.peek_kind_at(idx + 1) == TokenKind::OpenParenthesis) {
        auto after_p = scan_balanced_parens(idx + 1);
        if (!after_p) return false;
        idx = *after_p;
    }
    if (base_.peek_kind_at(idx) != TokenKind::Identifier) return false;
    idx = scan_dimensions(idx + 1);
    return base_.peek_kind_at(idx) == TokenKind::OpenParenthesis;
}

bool Parser::is_variable_declaration() {
    size_t idx = 0;
    while (SyntaxFacts::is_declaration_modifier(base_.peek_kind_at(idx))) {
        if (base_.peek_kind_at(idx) == TokenKind::VarKeyword) return true;
        idx++;
    }

    auto k = base_.peek_kind_at(idx);
    if (SyntaxFacts::get_integer_type(k) != SyntaxKind::Unknown ||
        SyntaxFacts::get_keyword_type(k) != SyntaxKind::Unknown ||
        k == TokenKind::StructKeyword || k == TokenKind::UnionKeyword ||
        k == TokenKind::EnumKeyword || k == TokenKind::VirtualKeyword) {
        return base_.peek_kind_at(idx + 1) != TokenKind::Apostrophe;
    }

    if (k == TokenKind::TypeKeyword && base_.peek_kind_at(idx + 1) == TokenKind::OpenParenthesis) {
        auto after = scan_balanced_parens(idx + 1);
        return after && base_.peek_kind_at(*after) == TokenKind::Identifier;
    }

    if (k == TokenKind::Identifier || k == TokenKind::UnitSystemName) {
        if (auto after_name_only = scan_qualified_name(idx)) {
            size_t after_type = scan_dimensions(*after_name_only);
            if (base_.peek_kind_at(after_type) == TokenKind::Identifier) {
                if (idx == 0 && is_hierarchy_instantiation(0)) return false;
                size_t after_name = scan_dimensions(after_type + 1);
                auto ak = base_.peek_kind_at(after_name);
                return ak == TokenKind::Semicolon || ak == TokenKind::Comma || ak == TokenKind::Equals;
            }
        }
    }
    return false;
}

} // namespace vfe::parsing
