#include "vfe/parsing/parser.hpp"

#include <algorithm>

#include "vfe/diagnostics/diag_code.g.hpp"
#include "vfe/syntax/syntax_facts.hpp"

namespace vfe::parsing {

using namespace vfe::syntax;
using vfe::diagnostics::DiagCode;

MemberSyntax* Parser::parse_member() {
    if (!base_.enter_recursion()) return nullptr;
    auto attributes = parse_attributes();
    auto* result = parse_member_inner(attributes);
    if (!result && !attributes.empty()) {
        auto loc = base_.peek().location;
        base_.add_diag(DiagCode::ExpectedMember, loc);
        result = make<EmptyMemberSyntax>(attributes, make_token_list({}), Token::create_missing(TokenKind::Semicolon, loc));
    }
    base_.leave_recursion();
    return result;
}

MemberSyntax* Parser::parse_member_inner(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kind = base_.peek_kind();
    if (kind == TokenKind::EndOfFile || SyntaxFacts::is_end_keyword(kind))
        return nullptr;

    if (SyntaxFacts::is_port_direction(kind))
        return parse_port_declaration(attributes);
    if (SyntaxFacts::is_net_type(kind))
        return parse_net_declaration(attributes);
    if (SyntaxFacts::is_gate_type(kind))
        return parse_primitive_instantiation(attributes);

    switch (kind) {
        case TokenKind::Semicolon:
            return make<EmptyMemberSyntax>(attributes, TokenList::empty_list(), base_.consume());

        case TokenKind::ModuleKeyword:
        case TokenKind::MacromoduleKeyword:
        case TokenKind::InterfaceKeyword:
        case TokenKind::ProgramKeyword:
        case TokenKind::PackageKeyword:
            if (kind == TokenKind::InterfaceKeyword && base_.peek_kind_at(1) == TokenKind::ClassKeyword)
                return parse_class_declaration(attributes);
            if (kind == TokenKind::ProgramKeyword && base_.peek_kind_at(1) == TokenKind::Semicolon)
                return parse_anonymous_program(attributes);
            return parse_module_declaration(attributes);

        case TokenKind::ClassKeyword:
            return parse_class_declaration(attributes);
        case TokenKind::VirtualKeyword:
            if (base_.peek_kind_at(1) == TokenKind::ClassKeyword)
                return parse_class_declaration(attributes);
            break;

        case TokenKind::FunctionKeyword:
        case TokenKind::TaskKeyword:
            return parse_function_declaration(attributes);
        case TokenKind::ParameterKeyword:
        case TokenKind::LocalParamKeyword:
            return parse_parameter_declaration_statement(attributes);
        case TokenKind::SpecParamKeyword:
            return parse_specparam_declaration(attributes);
        case TokenKind::DefParamKeyword:
            return parse_defparam(attributes);
        case TokenKind::TypedefKeyword:
            return parse_typedef_declaration(attributes);
        case TokenKind::NetTypeKeyword:
            return parse_net_type_declaration(attributes);
        case TokenKind::ImportKeyword:
            return base_.peek_kind_at(1) == TokenKind::StringLiteral
                ? static_cast<MemberSyntax*>(parse_dpi_import(attributes))
                : static_cast<MemberSyntax*>(parse_package_import_declaration(attributes));
        case TokenKind::ExportKeyword:
            return base_.peek_kind_at(1) == TokenKind::StringLiteral
                ? static_cast<MemberSyntax*>(parse_dpi_export(attributes))
                : parse_package_export_declaration(attributes);
        case TokenKind::AssignKeyword:
            return parse_continuous_assign(attributes);
        case TokenKind::AliasKeyword:
            return parse_net_alias(attributes);
        case TokenKind::InitialKeyword:
        case TokenKind::FinalKeyword:
        case TokenKind::AlwaysKeyword:
        case TokenKind::AlwaysCombKeyword:
        case TokenKind::AlwaysFFKeyword:
        case TokenKind::AlwaysLatchKeyword:
            return parse_procedural_block(attributes);
        case TokenKind::GenVarKeyword:
            return parse_genvar_declaration(attributes);
        case TokenKind::GenerateKeyword:
            return parse_generate_region(attributes);
        case TokenKind::ForKeyword:
            return parse_loop_generate(attributes);
        case TokenKind::IfKeyword:
            return parse_if_generate(attributes);
        case TokenKind::CaseKeyword:
            return parse_case_generate(attributes);
        case TokenKind::BeginKeyword:
            return parse_generate_block(attributes, nullptr);
        case TokenKind::TimeUnitKeyword:
        case TokenKind::TimePrecisionKeyword:
            return parse_time_units_declaration(attributes);
        case TokenKind::ModPortKeyword:
            return parse_modport_declaration(attributes);
        case TokenKind::ClockingKeyword:
        case TokenKind::GlobalKeyword:
            return parse_clocking_declaration(attributes);
        case TokenKind::DefaultKeyword: {
            auto next = base_.peek_kind_at(1);
            if (next == TokenKind::ClockingKeyword) {
                if (base_.peek_kind_at(2) == TokenKind::Identifier && base_.peek_kind_at(3) == TokenKind::Semicolon) {
                    auto def_kw = base_.consume();
                    auto clk_kw = base_.consume();
                    auto name = base_.consume();
                    auto semi = base_.consume();
                    return make<DefaultClockingReferenceSyntax>(attributes, def_kw, clk_kw, name, semi);
                }
                return parse_clocking_declaration(attributes);
            }
            if (next == TokenKind::DisableKeyword) {
                auto def_kw = base_.consume();
                auto dis_kw = base_.consume();
                auto iff_kw = base_.expect(TokenKind::IffKeyword);
                auto* expr = parse_expression();
                auto semi = base_.expect(TokenKind::Semicolon);
                return make<DefaultDisableDeclarationSyntax>(attributes, def_kw, dis_kw, iff_kw, expr, semi);
            }
            return nullptr;
        }
        case TokenKind::CoverGroupKeyword:
            return parse_covergroup_declaration(attributes);
        case TokenKind::PropertyKeyword:
            return parse_property_declaration(attributes);
        case TokenKind::SequenceKeyword:
            return parse_sequence_declaration(attributes);
        case TokenKind::CheckerKeyword:
            return parse_checker_declaration(attributes);
        case TokenKind::LetKeyword:
            return parse_let_declaration(attributes);
        case TokenKind::ConstraintKeyword:
            return parse_constraint_declaration(attributes, TokenList::empty_list());
        case TokenKind::BindKeyword:
            return parse_bind_directive(attributes);
        case TokenKind::SpecifyKeyword:
            return parse_specify_block(attributes);
        case TokenKind::PrimitiveKeyword:
            return parse_udp_declaration(attributes);
        case TokenKind::ConfigKeyword:
            return parse_config_declaration(attributes);
        case TokenKind::ExternKeyword:
            return parse_extern_member(attributes);
        case TokenKind::AssertKeyword:
        case TokenKind::AssumeKeyword:
        case TokenKind::CoverKeyword:
        case TokenKind::RestrictKeyword:
        case TokenKind::ExpectKeyword:
            return parse_assertion_member(attributes, nullptr);
        case TokenKind::SystemIdentifier:
            return parse_elab_system_task(attributes);
        case TokenKind::Identifier:
            if (base_.peek_kind_at(1) == TokenKind::Colon &&
                (base_.peek_kind_at(2) == TokenKind::BeginKeyword ||
                 base_.peek_kind_at(2) == TokenKind::AssertKeyword ||
                 base_.peek_kind_at(2) == TokenKind::AssumeKeyword ||
                 base_.peek_kind_at(2) == TokenKind::CoverKeyword ||
                 base_.peek_kind_at(2) == TokenKind::RestrictKeyword ||
                 base_.peek_kind_at(2) == TokenKind::ExpectKeyword)) {
                auto* label = parse_named_label();
                switch (base_.peek_kind()) {
                    case TokenKind::BeginKeyword:
                        return parse_generate_block(attributes, label);
                    case TokenKind::AssertKeyword:
                    case TokenKind::AssumeKeyword:
                    case TokenKind::CoverKeyword:
                    case TokenKind::RestrictKeyword:
                    case TokenKind::ExpectKeyword:
                        return parse_assertion_member(attributes, label);
                    default:
                        return parse_member_inner(attributes);
                }
            }
            break;
        case TokenKind::StaticKeyword:
            if (base_.peek_kind_at(1) == TokenKind::ConstraintKeyword) {
                std::vector<Token> q{base_.consume()};
                return parse_constraint_declaration(attributes, make_token_list(q));
            }
            break;
        default:
            break;
    }

    if (is_hierarchy_instantiation(0))
        return parse_hierarchy_instantiation(attributes);
    if (is_scoped_checker_instantiation(0))
        return parse_checker_instantiation(attributes);
    if (kind == TokenKind::Identifier &&
        base_.peek_kind_at(1) == TokenKind::OpenParenthesis &&
        SyntaxFacts::is_drive_strength(base_.peek_kind_at(2)) &&
        base_.peek_kind_at(3) == TokenKind::Comma) {
        return parse_primitive_instantiation(attributes);
    }
    if (kind == TokenKind::Identifier &&
        base_.peek_kind_at(1) == TokenKind::Dot &&
        base_.peek_kind_at(2) == TokenKind::Identifier &&
        base_.peek_kind_at(3) == TokenKind::Identifier) {
        return parse_port_declaration(attributes);
    }
    if (is_variable_declaration())
        return parse_data_declaration(attributes);
    if (kind == TokenKind::Identifier && base_.peek_kind_at(1) == TokenKind::Hash) {
        auto net_type = base_.consume();
        if (auto* delay = parse_delay3()) {
            auto decls = parse_declarators();
            auto semi = base_.expect(TokenKind::Semicolon);
            return make<UserDefinedNetDeclarationSyntax>(attributes, net_type, delay, decls, semi);
        }
    }
    return nullptr;
}

// --- Modules, Interfaces, Programs, Packages ---

ModuleDeclarationSyntax* Parser::parse_module_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto start_kw = base_.peek_kind();
    auto decl_kind = SyntaxFacts::get_module_declaration_kind(start_kw);
    auto end_kind = SyntaxFacts::get_module_end_kind(start_kw);

    auto* header = parse_module_header();
    if (decl_kind == SyntaxKind::PackageDeclaration)
        meta_.package_names.emplace_back(header->name.value_text());
    else
        meta_.module_names.emplace_back(header->name.value_text());

    std::vector<MemberSyntax*> members;
    while (!base_.is_at_end() && base_.peek_kind() != end_kind) {
        if (auto* m = parse_member()) {
            members.push_back(m);
        } else {
            base_.add_diag(DiagCode::ExpectedMember, base_.peek().location);
            base_.skip_token();
        }
    }

    auto end_mod = base_.expect(end_kind);
    auto* block_name = parse_named_block_clause();
    return make<ModuleDeclarationSyntax>(decl_kind, attributes, header, make_list(members), end_mod, block_name);
}

ModuleHeaderSyntax* Parser::parse_module_header() {
    auto kw = base_.consume();
    auto kind = SyntaxFacts::get_module_header_kind(kw.kind);
    Token lifetime = SyntaxFacts::is_lifetime_modifier(base_.peek_kind()) ? base_.consume() : Token::empty();
    auto name = base_.expect(TokenKind::Identifier);

    std::vector<PackageImportDeclarationSyntax*> imports;
    while (base_.peek_kind() == TokenKind::ImportKeyword)
        imports.push_back(parse_package_import_declaration(SyntaxList<AttributeInstanceSyntax>::empty_list()));

    ParameterPortListSyntax* parameters = base_.peek_kind() == TokenKind::Hash ? parse_parameter_port_list() : nullptr;
    PortListSyntax* ports = base_.peek_kind() == TokenKind::OpenParenthesis ? parse_port_list() : nullptr;
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<ModuleHeaderSyntax>(kind, kw, lifetime, name, make_list(imports), parameters, ports, semi);
}

ParameterPortListSyntax* Parser::parse_parameter_port_list() {
    auto hash = base_.expect(TokenKind::Hash);
    auto op = base_.expect(TokenKind::OpenParenthesis);
    std::vector<SyntaxElement<ParameterDeclarationBaseSyntax>> decls;
    bool in_type_param = false;
    if (base_.peek_kind() != TokenKind::CloseParenthesis) {
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
            decls.emplace_back(parse_parameter_declaration(true, in_type_param));
            if (auto comma = base_.consume_if(TokenKind::Comma)) decls.emplace_back(*comma);
            else break;
        }
    }
    auto cp = base_.expect(TokenKind::CloseParenthesis);
    return make<ParameterPortListSyntax>(hash, op, make_sep_list(decls), cp);
}

PortListSyntax* Parser::parse_port_list() {
    if (base_.peek_kind_at(1) == TokenKind::Dot &&
        base_.peek_kind_at(2) == TokenKind::Star &&
        base_.peek_kind_at(3) == TokenKind::CloseParenthesis) {
        auto op = base_.consume();
        auto dot = base_.consume();
        auto star = base_.consume();
        auto cp = base_.consume();
        return make<WildcardPortListSyntax>(op, dot, star, cp);
    }

    if (base_.peek_kind_at(1) == TokenKind::CloseParenthesis) {
        auto op = base_.consume();
        auto cp = base_.consume();
        return make<AnsiPortListSyntax>(op, SeparatedSyntaxList<MemberSyntax>::empty_list(), cp);
    }

    return is_ansi_port_list()
        ? static_cast<PortListSyntax*>(parse_ansi_port_list())
        : static_cast<PortListSyntax*>(parse_non_ansi_port_list());
}

bool Parser::is_ansi_port_list() {
    size_t idx = 1;
    while (base_.peek_kind_at(idx) == TokenKind::OpenParenthesis && base_.peek_kind_at(idx + 1) == TokenKind::Star) {
        auto after = scan_balanced_parens(idx);
        if (!after) break;
        idx = *after;
    }
    auto k = base_.peek_kind_at(idx);
    if (SyntaxFacts::is_port_direction(k) ||
        SyntaxFacts::is_net_type(k) ||
        k == TokenKind::VarKeyword || k == TokenKind::InterfaceKeyword || k == TokenKind::ConstKeyword ||
        SyntaxFacts::get_integer_type(k) != SyntaxKind::Unknown ||
        SyntaxFacts::get_keyword_type(k) != SyntaxKind::Unknown ||
        k == TokenKind::StructKeyword || k == TokenKind::UnionKeyword || k == TokenKind::EnumKeyword) {
        return true;
    }

    if (k == TokenKind::Identifier || k == TokenKind::UnitSystemName) {
        if (auto after_q = scan_qualified_name(idx)) {
            auto next = base_.peek_kind_at(*after_q);
            if (next == TokenKind::Dot &&
                base_.peek_kind_at(*after_q + 1) == TokenKind::Identifier &&
                base_.peek_kind_at(*after_q + 2) == TokenKind::Identifier) {
                return true;
            }
            if (next == TokenKind::Identifier)
                return true;
        }
    }
    return false;
}

AnsiPortListSyntax* Parser::parse_ansi_port_list() {
    auto op = base_.expect(TokenKind::OpenParenthesis);
    std::vector<SyntaxElement<MemberSyntax>> ports;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
        auto attrs = parse_attributes();
        ports.emplace_back(parse_ansi_port(attrs));
        if (auto comma = base_.consume_if(TokenKind::Comma)) {
            ports.emplace_back(*comma);
            if (base_.peek_kind() == TokenKind::CloseParenthesis) break;
        } else {
            break;
        }
    }
    auto cp = base_.expect(TokenKind::CloseParenthesis);
    return make<AnsiPortListSyntax>(op, make_sep_list(ports), cp);
}

MemberSyntax* Parser::parse_ansi_port(SyntaxList<AttributeInstanceSyntax> attributes) {
    bool dir_ahead = SyntaxFacts::is_port_direction(base_.peek_kind())
        ? base_.peek_kind_at(1) == TokenKind::Dot
        : base_.peek_kind() == TokenKind::Dot;
    if (dir_ahead) {
        Token dir = SyntaxFacts::is_port_direction(base_.peek_kind()) ? base_.consume() : Token::empty();
        auto dot = base_.expect(TokenKind::Dot);
        auto name = base_.expect(TokenKind::Identifier);
        auto op = base_.expect(TokenKind::OpenParenthesis);
        ExpressionSyntax* expr = base_.peek_kind() == TokenKind::CloseParenthesis ? nullptr : parse_expression();
        auto cp = base_.expect(TokenKind::CloseParenthesis);
        return make<ExplicitAnsiPortSyntax>(attributes, dir, dot, name, op, expr, cp);
    }

    auto* header = parse_port_header(true);
    auto* decl = parse_declarator();
    return make<ImplicitAnsiPortSyntax>(attributes, header, decl);
}

PortHeaderSyntax* Parser::parse_port_header(bool /*is_ansi*/) {
    auto k = base_.peek_kind();
    if (k == TokenKind::InterfaceKeyword) {
        auto kw = base_.consume();
        auto* modport = parse_dot_member_clause();
        return make<InterfacePortHeaderSyntax>(kw, modport);
    }
    if (k == TokenKind::Identifier &&
        base_.peek_kind_at(1) == TokenKind::Dot &&
        base_.peek_kind_at(2) == TokenKind::Identifier) {
        auto name = base_.consume();
        auto* modport = parse_dot_member_clause();
        return make<InterfacePortHeaderSyntax>(name, modport);
    }

    auto const_kw = base_.consume_if_or_empty(TokenKind::ConstKeyword);
    Token dir = SyntaxFacts::is_port_direction(base_.peek_kind()) ? base_.consume() : Token::empty();

    if (dir.kind == TokenKind::RefKeyword || base_.peek_kind() == TokenKind::VarKeyword || !const_kw.is_empty()) {
        auto static_kw = base_.consume_if_or_empty(TokenKind::StaticKeyword);
        auto var_kw = base_.consume_if_or_empty(TokenKind::VarKeyword);
        auto* dt = parse_port_data_type();
        return make<VariablePortHeaderSyntax>(const_kw, dir, static_kw, var_kw, dt);
    }

    if (SyntaxFacts::is_net_type(base_.peek_kind())) {
        auto net_type = base_.consume();
        auto* dt = parse_port_data_type();
        return make<NetPortHeaderSyntax>(dir, net_type, dt);
    }

    auto* dt = parse_port_data_type();
    return make<VariablePortHeaderSyntax>(const_kw, dir, Token::empty(), Token::empty(), dt);
}

DataTypeSyntax* Parser::parse_port_data_type() {
    if (base_.peek_kind() == TokenKind::Identifier) {
        if (auto after = scan_qualified_name(0); after && base_.peek_kind_at(scan_dimensions(*after)) == TokenKind::Identifier)
            return parse_data_type(false);
        return make<ImplicitTypeSyntax>(Token::empty(), SyntaxList<VariableDimensionSyntax>::empty_list(), Token::empty());
    }
    return parse_data_type(true);
}

DotMemberClauseSyntax* Parser::parse_dot_member_clause() {
    if (base_.peek_kind() != TokenKind::Dot) return nullptr;
    auto dot = base_.consume();
    auto name = base_.expect(TokenKind::Identifier);
    return make<DotMemberClauseSyntax>(dot, name);
}

NonAnsiPortListSyntax* Parser::parse_non_ansi_port_list() {
    auto op = base_.expect(TokenKind::OpenParenthesis);
    std::vector<SyntaxElement<NonAnsiPortSyntax>> ports;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
        auto k = base_.peek_kind();
        if (k == TokenKind::Comma) {
            ports.emplace_back(make<EmptyNonAnsiPortSyntax>(Token::empty()));
            ports.emplace_back(base_.consume());
            continue;
        }
        if (k == TokenKind::Dot) {
            auto dot = base_.consume();
            auto name = base_.expect(TokenKind::Identifier);
            auto op2 = base_.expect(TokenKind::OpenParenthesis);
            PortExpressionSyntax* expr = base_.peek_kind() == TokenKind::CloseParenthesis ? nullptr : parse_port_expression();
            auto cp2 = base_.expect(TokenKind::CloseParenthesis);
            ports.emplace_back(make<ExplicitNonAnsiPortSyntax>(dot, name, op2, expr, cp2));
        } else {
            ports.emplace_back(make<ImplicitNonAnsiPortSyntax>(parse_port_expression()));
        }
        if (auto comma = base_.consume_if(TokenKind::Comma)) ports.emplace_back(*comma);
        else break;
    }
    auto cp = base_.expect(TokenKind::CloseParenthesis);
    return make<NonAnsiPortListSyntax>(op, make_sep_list(ports), cp);
}

PortExpressionSyntax* Parser::parse_port_expression() {
    if (base_.peek_kind() == TokenKind::OpenBrace) {
        auto ob = base_.consume();
        std::vector<SyntaxElement<PortReferenceSyntax>> refs;
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseBrace) {
            refs.emplace_back(parse_port_reference());
            if (auto comma = base_.consume_if(TokenKind::Comma)) refs.emplace_back(*comma);
            else break;
        }
        auto cb = base_.expect(TokenKind::CloseBrace);
        return make<PortConcatenationSyntax>(ob, make_sep_list(refs), cb);
    }
    return parse_port_reference();
}

PortReferenceSyntax* Parser::parse_port_reference() {
    auto name = base_.expect(TokenKind::Identifier);
    ElementSelectSyntax* sel = base_.peek_kind() == TokenKind::OpenBracket ? parse_element_select() : nullptr;
    return make<PortReferenceSyntax>(name, sel);
}

AnonymousProgramSyntax* Parser::parse_anonymous_program(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::ProgramKeyword);
    auto semi = base_.expect(TokenKind::Semicolon);
    std::vector<MemberSyntax*> members;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndProgramKeyword) {
        if (auto* m = parse_member()) members.push_back(m);
        else base_.skip_token();
    }
    auto end_prog = base_.expect(TokenKind::EndProgramKeyword);
    return make<AnonymousProgramSyntax>(attributes, kw, semi, make_list(members), end_prog);
}

// --- Parameters, Data, Nets, Typedefs, Ports, Imports ---

ParameterDeclarationStatementSyntax* Parser::parse_parameter_declaration_statement(SyntaxList<AttributeInstanceSyntax> attributes) {
    bool in_type_param = false;
    auto* param = parse_parameter_declaration(false, in_type_param);
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<ParameterDeclarationStatementSyntax>(attributes, param, semi);
}

ParameterDeclarationBaseSyntax* Parser::parse_parameter_declaration(bool in_port_list, bool& in_type_param) {
    Token kw = (base_.peek_kind() == TokenKind::ParameterKeyword || base_.peek_kind() == TokenKind::LocalParamKeyword)
        ? base_.consume()
        : Token::empty();
    if (!kw.is_empty())
        in_type_param = false;

    bool explicit_type_kw = (base_.peek_kind() == TokenKind::TypeKeyword && base_.peek_kind_at(1) != TokenKind::OpenParenthesis);
    bool inherited_type = false;
    if (!explicit_type_kw && in_port_list && in_type_param) {
        auto k = base_.peek_kind();
        // Check if this starts an explicit value-parameter data type (switches out of type mode)
        bool starts_value_type =
            SyntaxFacts::get_integer_type(k) != SyntaxKind::Unknown ||
            SyntaxFacts::get_keyword_type(k) != SyntaxKind::Unknown ||
            k == TokenKind::SignedKeyword || k == TokenKind::UnsignedKeyword ||
            k == TokenKind::OpenBracket || k == TokenKind::StructKeyword ||
            k == TokenKind::UnionKeyword || k == TokenKind::EnumKeyword ||
            k == TokenKind::VirtualKeyword || k == TokenKind::TypeKeyword;
        if (!starts_value_type && (k == TokenKind::Identifier || k == TokenKind::UnitSystemName)) {
            if (auto after = scan_qualified_name(0); after && base_.peek_kind_at(scan_dimensions(*after)) == TokenKind::Identifier)
                starts_value_type = true;
        }
        if (starts_value_type) {
            in_type_param = false;
        } else {
            inherited_type = true;
        }
    }

    if (explicit_type_kw || inherited_type) {
        in_type_param = true;
        Token type_kw = explicit_type_kw ? base_.consume() : Token::empty();
        auto* restriction = explicit_type_kw ? parse_forward_type_restriction() : nullptr;
        std::vector<SyntaxElement<TypeAssignmentSyntax>> decls;
        while (true) {
            auto name = base_.expect(TokenKind::Identifier);
            EqualsTypeClauseSyntax* assign = nullptr;
            if (base_.peek_kind() == TokenKind::Equals) {
                auto eq = base_.consume();
                // As for an interface typedef, keep instance selectors in the path.
                const bool dotted = base_.peek_kind() == TokenKind::Identifier &&
                    base_.peek_kind_at(scan_dimensions(1)) == TokenKind::Dot;
                DataTypeSyntax* dt = dotted ? make<NamedTypeSyntax>(parse_name(NameOptions::None))
                                            : parse_data_type(false);
                assign = make<EqualsTypeClauseSyntax>(eq, dt);
            }
            decls.emplace_back(make<TypeAssignmentSyntax>(name, assign));
            if (!in_port_list && base_.peek_kind() == TokenKind::Comma) decls.emplace_back(base_.consume());
            else break;
        }
        return make<TypeParameterDeclarationSyntax>(kw, type_kw, restriction, make_sep_list(decls));
    }

    auto* dt = parse_port_data_type();
    auto declarators = in_port_list
        ? make_single_sep_list(parse_declarator(true))
        : parse_declarators(true);
    return make<ParameterDeclarationSyntax>(kw, dt, declarators);
}

DataDeclarationSyntax* Parser::parse_data_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    std::vector<Token> mods;
    while (SyntaxFacts::is_declaration_modifier(base_.peek_kind()))
        mods.push_back(base_.consume());
    auto* dt = parse_port_data_type();
    auto decls = parse_declarators();
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<DataDeclarationSyntax>(attributes, make_token_list(mods), dt, decls, semi);
}

NetDeclarationSyntax* Parser::parse_net_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto net_type = base_.consume();
    auto* strength = parse_net_strength();
    Token expansion_hint = (base_.peek_kind() == TokenKind::VectoredKeyword || base_.peek_kind() == TokenKind::ScalaredKeyword)
        ? base_.consume()
        : Token::empty();
    auto* dt = parse_port_data_type();
    auto* delay = parse_delay3();
    auto decls = parse_declarators();
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<NetDeclarationSyntax>(attributes, net_type, strength, expansion_hint, dt, delay, decls, semi);
}

MemberSyntax* Parser::parse_typedef_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto typedef_kw = base_.expect(TokenKind::TypedefKeyword);
    if (auto* fwd = try_parse_forward_typedef(attributes, typedef_kw))
        return fwd;
    DataTypeSyntax* dt = nullptr;
    if (base_.peek_kind() == TokenKind::Identifier) {
        size_t after_dims = scan_dimensions(1);
        if (base_.peek_kind_at(after_dims) == TokenKind::Dot) {
            // IEEE 1800 §6.18 interface-based typedef: `typedef iface_port[idx].type_id name;`
            dt = make<NamedTypeSyntax>(parse_name(NameOptions::None));
        }
    }
    if (!dt) dt = parse_data_type(false);
    auto name = base_.expect(TokenKind::Identifier);
    auto dims = parse_variable_dimensions();
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<TypedefDeclarationSyntax>(attributes, typedef_kw, dt, name, dims, semi);
}

MemberSyntax* Parser::try_parse_forward_typedef(SyntaxList<AttributeInstanceSyntax> attributes, const Token& typedef_kw) {
    auto k = base_.peek_kind();
    if (k == TokenKind::Identifier && base_.peek_kind_at(1) == TokenKind::Semicolon) {
        auto name = base_.consume();
        auto semi = base_.consume();
        return make<ForwardTypedefDeclarationSyntax>(attributes, typedef_kw, nullptr, name, semi);
    }

    bool is_forward = false;
    switch (k) {
        case TokenKind::ClassKeyword:
            is_forward = true;
            break;
        case TokenKind::InterfaceKeyword:
            is_forward = base_.peek_kind_at(1) == TokenKind::ClassKeyword;
            break;
        case TokenKind::EnumKeyword:
        case TokenKind::StructKeyword:
        case TokenKind::UnionKeyword:
            is_forward = base_.peek_kind_at(1) == TokenKind::Identifier &&
                         base_.peek_kind_at(2) == TokenKind::Semicolon;
            break;
        default:
            break;
    }
    if (!is_forward) return nullptr;
    auto* restriction = parse_forward_type_restriction();
    auto name = base_.expect(TokenKind::Identifier);
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<ForwardTypedefDeclarationSyntax>(attributes, typedef_kw, restriction, name, semi);
}

ForwardTypeRestrictionSyntax* Parser::parse_forward_type_restriction() {
    auto k = base_.peek_kind();
    if (k == TokenKind::InterfaceKeyword && base_.peek_kind_at(1) == TokenKind::ClassKeyword) {
        auto kw1 = base_.consume();
        auto kw2 = base_.consume();
        return make<ForwardTypeRestrictionSyntax>(kw1, kw2);
    }
    if (k == TokenKind::ClassKeyword || k == TokenKind::StructKeyword ||
        k == TokenKind::UnionKeyword || k == TokenKind::EnumKeyword) {
        auto kw1 = base_.consume();
        return make<ForwardTypeRestrictionSyntax>(kw1, Token::empty());
    }
    return nullptr;
}

NetTypeDeclarationSyntax* Parser::parse_net_type_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::NetTypeKeyword);
    auto* dt = parse_data_type(false);
    auto name = base_.expect(TokenKind::Identifier);
    WithFunctionClauseSyntax* with_fn = nullptr;
    if (base_.peek_kind() == TokenKind::WithKeyword) {
        auto with_kw = base_.consume();
        auto* fn_name = parse_name();
        with_fn = make<WithFunctionClauseSyntax>(with_kw, fn_name);
    }
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<NetTypeDeclarationSyntax>(attributes, kw, dt, name, with_fn, semi);
}

PortDeclarationSyntax* Parser::parse_port_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto* header = parse_port_header(false);
    auto decls = parse_declarators();
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<PortDeclarationSyntax>(attributes, header, decls, semi);
}

PackageImportDeclarationSyntax* Parser::parse_package_import_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::ImportKeyword);
    auto items = parse_package_import_items();
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<PackageImportDeclarationSyntax>(attributes, kw, items, semi);
}

MemberSyntax* Parser::parse_package_export_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::ExportKeyword);
    if (base_.peek_kind() == TokenKind::Star &&
        base_.peek_kind_at(1) == TokenKind::DoubleColon &&
        base_.peek_kind_at(2) == TokenKind::Star) {
        auto s1 = base_.consume();
        auto dc = base_.consume();
        auto s2 = base_.consume();
        auto semi = base_.expect(TokenKind::Semicolon);
        return make<PackageExportAllDeclarationSyntax>(attributes, kw, s1, dc, s2, semi);
    }
    auto items = parse_package_import_items();
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<PackageExportDeclarationSyntax>(attributes, kw, items, semi);
}

SeparatedSyntaxList<PackageImportItemSyntax> Parser::parse_package_import_items() {
    std::vector<SyntaxElement<PackageImportItemSyntax>> items;
    while (true) {
        auto pkg = base_.expect(TokenKind::Identifier);
        auto dc = base_.expect(TokenKind::DoubleColon);
        auto item = base_.peek_kind() == TokenKind::Star ? base_.consume() : base_.expect(TokenKind::Identifier);
        items.emplace_back(make<PackageImportItemSyntax>(pkg, dc, item));
        if (auto comma = base_.consume_if(TokenKind::Comma)) items.emplace_back(*comma);
        else break;
    }
    return make_sep_list(items);
}

// --- Continuous Assign, Alias, Procedural Blocks ---

ContinuousAssignSyntax* Parser::parse_continuous_assign(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto assign = base_.expect(TokenKind::AssignKeyword);
    auto* strength = parse_drive_strength();
    auto* delay = parse_delay3();
    auto* first = parse_expression_or_assignment();
    SeparatedSyntaxList<ExpressionSyntax> assignments;
    if (base_.peek_kind() != TokenKind::Comma) {
        assignments = make_single_sep_list(first);
    } else {
        std::vector<SyntaxElement<ExpressionSyntax>> list;
        list.reserve(4);
        list.emplace_back(first);
        while (auto comma = base_.consume_if(TokenKind::Comma)) {
            list.emplace_back(*comma);
            list.emplace_back(parse_expression_or_assignment());
        }
        assignments = make_sep_list(list);
    }
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<ContinuousAssignSyntax>(attributes, assign, strength, delay, assignments, semi);
}

NetAliasSyntax* Parser::parse_net_alias(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::AliasKeyword);
    std::vector<SyntaxElement<ExpressionSyntax>> nets;
    while (true) {
        nets.emplace_back(parse_expression());
        if (auto eq = base_.consume_if(TokenKind::Equals)) nets.emplace_back(*eq);
        else break;
    }
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<NetAliasSyntax>(attributes, kw, make_sep_list(nets), semi);
}

ProceduralBlockSyntax* Parser::parse_procedural_block(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.consume();
    auto* stmt = parse_statement();
    return make<ProceduralBlockSyntax>(SyntaxFacts::get_procedural_block_kind(kw.kind), attributes, kw, stmt);
}

// --- Generate Constructs ---

GenvarDeclarationSyntax* Parser::parse_genvar_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::GenVarKeyword);
    std::vector<SyntaxElement<IdentifierNameSyntax>> ids;
    while (true) {
        ids.emplace_back(make<IdentifierNameSyntax>(base_.expect(TokenKind::Identifier)));
        if (auto comma = base_.consume_if(TokenKind::Comma)) ids.emplace_back(*comma);
        else break;
    }
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<GenvarDeclarationSyntax>(attributes, kw, make_sep_list(ids), semi);
}

GenerateRegionSyntax* Parser::parse_generate_region(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::GenerateKeyword);
    std::vector<MemberSyntax*> members;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndGenerateKeyword) {
        if (auto* m = parse_member()) members.push_back(m);
        else base_.skip_token();
    }
    auto end_gen = base_.expect(TokenKind::EndGenerateKeyword);
    return make<GenerateRegionSyntax>(attributes, kw, make_list(members), end_gen);
}

GenerateBlockSyntax* Parser::parse_generate_block(SyntaxList<AttributeInstanceSyntax> attributes, NamedLabelSyntax* label) {
    auto begin = base_.expect(TokenKind::BeginKeyword);
    auto* begin_name = parse_named_block_clause();
    std::vector<MemberSyntax*> members;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndKeyword) {
        if (auto* m = parse_member()) members.push_back(m);
        else base_.skip_token();
    }
    auto end = base_.expect(TokenKind::EndKeyword);
    auto* end_name = parse_named_block_clause();
    return make<GenerateBlockSyntax>(attributes, label, begin, begin_name, make_list(members), end, end_name);
}

LoopGenerateSyntax* Parser::parse_loop_generate(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::ForKeyword);
    auto op = base_.expect(TokenKind::OpenParenthesis);
    auto genvar = base_.consume_if_or_empty(TokenKind::GenVarKeyword);
    auto id = base_.expect(TokenKind::Identifier);
    auto eq = base_.expect(TokenKind::Equals);
    auto* init = parse_expression();
    auto semi1 = base_.expect(TokenKind::Semicolon);
    auto* stop = parse_expression();
    auto semi2 = base_.expect(TokenKind::Semicolon);
    auto* iter = parse_expression_or_assignment();
    auto cp = base_.expect(TokenKind::CloseParenthesis);
    auto* block = parse_generate_item();
    return make<LoopGenerateSyntax>(attributes, kw, op, genvar, id, eq, init, semi1, stop, semi2, iter, cp, block);
}

IfGenerateSyntax* Parser::parse_if_generate(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::IfKeyword);
    auto op = base_.expect(TokenKind::OpenParenthesis);
    auto* cond = parse_expression();
    auto cp = base_.expect(TokenKind::CloseParenthesis);
    auto* block = parse_generate_item();
    ElseClauseSyntax* else_clause = nullptr;
    if (base_.peek_kind() == TokenKind::ElseKeyword) {
        auto else_kw = base_.consume();
        auto* clause = parse_generate_item();
        else_clause = make<ElseClauseSyntax>(else_kw, clause);
    }
    return make<IfGenerateSyntax>(attributes, kw, op, cond, cp, block, else_clause);
}

CaseGenerateSyntax* Parser::parse_case_generate(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::CaseKeyword);
    auto op = base_.expect(TokenKind::OpenParenthesis);
    auto* cond = parse_expression();
    auto cp = base_.expect(TokenKind::CloseParenthesis);
    std::vector<CaseItemSyntax*> items;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndCaseKeyword) {
        uint64_t before = base_.consumed_count();
        if (base_.peek_kind() == TokenKind::DefaultKeyword) {
            auto def_kw = base_.consume();
            auto colon = base_.consume_if_or_empty(TokenKind::Colon);
            auto* clause = parse_generate_item();
            items.push_back(make<DefaultCaseItemSyntax>(def_kw, colon, clause));
        } else {
            auto exprs = parse_expression_list(TokenKind::Colon);
            auto colon = base_.expect(TokenKind::Colon);
            auto* clause = parse_generate_item();
            items.push_back(make<StandardCaseItemSyntax>(exprs, colon, clause));
        }
        if (base_.consumed_count() == before) base_.skip_token();
    }
    auto endcase = base_.expect(TokenKind::EndCaseKeyword);
    return make<CaseGenerateSyntax>(attributes, kw, op, cond, cp, make_list(items), endcase);
}

MemberSyntax* Parser::parse_generate_item() {
    if (auto* m = parse_member()) return m;
    return make<EmptyMemberSyntax>(
        SyntaxList<AttributeInstanceSyntax>::empty_list(),
        TokenList::empty_list(),
        Token::create_missing(TokenKind::Semicolon, base_.peek().location));
}

// --- Instantiations ---

HierarchyInstantiationSyntax* Parser::parse_hierarchy_instantiation(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto type = base_.expect(TokenKind::Identifier);
    ParameterValueAssignmentSyntax* parameters = nullptr;
    if (base_.peek_kind() == TokenKind::Hash) {
        if (base_.peek_kind_at(1) == TokenKind::OpenParenthesis) {
            parameters = parse_parameter_value_assignment();
        } else {
            auto hash = base_.consume();
            auto* val = parse_delay_value();
            auto* ord = make<OrderedParamAssignmentSyntax>(val);
            parameters = make<ParameterValueAssignmentSyntax>(
                hash, Token::empty(), make_single_sep_list<ParamAssignmentSyntax>(ord), Token::empty());
        }
    }
    auto instances = parse_hierarchical_instances();
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<HierarchyInstantiationSyntax>(attributes, type, parameters, instances, semi);
}

CheckerInstantiationSyntax* Parser::parse_checker_instantiation(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto* type = parse_name(NameOptions::IsType);
    ParameterValueAssignmentSyntax* parameters = base_.peek_kind() == TokenKind::Hash ? parse_parameter_value_assignment() : nullptr;
    auto instances = parse_hierarchical_instances();
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<CheckerInstantiationSyntax>(attributes, type, parameters, instances, semi);
}

PrimitiveInstantiationSyntax* Parser::parse_primitive_instantiation(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto type = base_.consume();
    auto* strength = parse_net_strength();
    auto* delay = parse_delay3();
    auto instances = parse_hierarchical_instances();
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<PrimitiveInstantiationSyntax>(attributes, type, strength, delay, instances, semi);
}

SeparatedSyntaxList<HierarchicalInstanceSyntax> Parser::parse_hierarchical_instances() {
    std::vector<SyntaxElement<HierarchicalInstanceSyntax>> instances;
    while (true) {
        InstanceNameSyntax* decl = nullptr;
        if (base_.peek_kind() == TokenKind::Identifier) {
            auto name = base_.consume();
            auto dims = parse_variable_dimensions();
            decl = make<InstanceNameSyntax>(name, dims);
        }
        auto op = base_.expect(TokenKind::OpenParenthesis);
        auto conns = parse_port_connections();
        auto cp = base_.expect(TokenKind::CloseParenthesis);
        instances.emplace_back(make<HierarchicalInstanceSyntax>(decl, op, conns, cp));
        if (auto comma = base_.consume_if(TokenKind::Comma)) instances.emplace_back(*comma);
        else break;
    }
    return make_sep_list(instances);
}

SeparatedSyntaxList<PortConnectionSyntax> Parser::parse_port_connections() {
    if (base_.peek_kind() == TokenKind::CloseParenthesis)
        return SeparatedSyntaxList<PortConnectionSyntax>::empty_list();

    std::vector<SyntaxElement<PortConnectionSyntax>> conns;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
        if (base_.peek_kind() == TokenKind::Comma) {
            conns.emplace_back(make<EmptyPortConnectionSyntax>(SyntaxList<AttributeInstanceSyntax>::empty_list(), Token::empty()));
            conns.emplace_back(base_.consume());
            if (base_.peek_kind() == TokenKind::CloseParenthesis) {
                conns.emplace_back(make<EmptyPortConnectionSyntax>(SyntaxList<AttributeInstanceSyntax>::empty_list(), Token::empty()));
                break;
            }
            continue;
        }

        auto attrs = parse_attributes();
        if (base_.peek_kind() == TokenKind::Dot) {
            auto dot = base_.consume();
            if (base_.peek_kind() == TokenKind::Star) {
                auto star = base_.consume();
                conns.emplace_back(make<WildcardPortConnectionSyntax>(attrs, dot, star));
            } else {
                auto name = base_.expect(TokenKind::Identifier);
                Token op = Token::empty();
                Token cp = Token::empty();
                PropertyExprSyntax* expr = nullptr;
                if (base_.peek_kind() == TokenKind::OpenParenthesis) {
                    op = base_.consume();
                    if (base_.peek_kind() != TokenKind::CloseParenthesis)
                        expr = parse_property_expr();
                    cp = base_.expect(TokenKind::CloseParenthesis);
                }
                conns.emplace_back(make<NamedPortConnectionSyntax>(attrs, dot, name, op, expr, cp));
            }
        } else {
            conns.emplace_back(make<OrderedPortConnectionSyntax>(attrs, parse_property_expr()));
        }

        if (auto comma = base_.consume_if(TokenKind::Comma)) {
            conns.emplace_back(*comma);
            if (base_.peek_kind() == TokenKind::CloseParenthesis) {
                conns.emplace_back(make<EmptyPortConnectionSyntax>(SyntaxList<AttributeInstanceSyntax>::empty_list(), Token::empty()));
                break;
            }
        } else {
            break;
        }
    }
    return make_sep_list(conns);
}

// --- Functions & Tasks ---

static bool is_end_task_or_port(TokenKind k) noexcept {
    return k == TokenKind::EndTaskKeyword || SyntaxFacts::is_port_direction(k);
}

static bool is_end_function_or_port(TokenKind k) noexcept {
    return k == TokenKind::EndFunctionKeyword || SyntaxFacts::is_port_direction(k);
}

FunctionDeclarationSyntax* Parser::parse_function_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    bool is_task = base_.peek_kind() == TokenKind::TaskKeyword;
    auto* proto = parse_function_prototype();
    auto semi = base_.expect(TokenKind::Semicolon);
    auto end_kind = is_task ? TokenKind::EndTaskKeyword : TokenKind::EndFunctionKeyword;
    auto* is_end_fn = is_task ? &is_end_task_or_port : &is_end_function_or_port;

    std::vector<SyntaxNode*> items;
    while (!base_.is_at_end() && base_.peek_kind() != end_kind) {
        if (SyntaxFacts::is_port_direction(base_.peek_kind()) ||
            (base_.peek_kind() == TokenKind::ConstKeyword && base_.peek_kind_at(1) == TokenKind::RefKeyword)) {
            items.push_back(parse_port_declaration(SyntaxList<AttributeInstanceSyntax>::empty_list()));
        } else {
            auto chunk = parse_block_items(is_end_fn);
            for (auto* node : chunk) items.push_back(node);
            if (!base_.is_at_end() && base_.peek_kind() != end_kind &&
                !SyntaxFacts::is_port_direction(base_.peek_kind()) &&
                !(base_.peek_kind() == TokenKind::ConstKeyword && base_.peek_kind_at(1) == TokenKind::RefKeyword))
                base_.skip_token();
        }
    }
    auto end = base_.expect(end_kind);
    auto* end_block_name = parse_named_block_clause();
    return make<FunctionDeclarationSyntax>(
        is_task ? SyntaxKind::TaskDeclaration : SyntaxKind::FunctionDeclaration,
        attributes, proto, semi, make_list(items), end, end_block_name);
}

FunctionPrototypeSyntax* Parser::parse_function_prototype() {
    auto kw = base_.consume();
    bool is_fn = kw.kind == TokenKind::FunctionKeyword;
    std::vector<ClassSpecifierSyntax*> specifiers;
    while (base_.peek_kind() == TokenKind::Colon) {
        auto colon = base_.consume();
        auto spec = base_.consume();
        specifiers.push_back(make<ClassSpecifierSyntax>(colon, spec));
    }
    Token lifetime = SyntaxFacts::is_lifetime_modifier(base_.peek_kind()) ? base_.consume() : Token::empty();

    DataTypeSyntax* return_type = (is_fn && !is_function_name_without_return_type())
        ? parse_data_type(true)
        : static_cast<DataTypeSyntax*>(make<ImplicitTypeSyntax>(
              Token::empty(), SyntaxList<VariableDimensionSyntax>::empty_list(), Token::empty()));

    NameSyntax* name = base_.peek_kind() == TokenKind::NewKeyword
        ? static_cast<NameSyntax*>(make<KeywordNameSyntax>(SyntaxKind::ConstructorName, base_.consume()))
        : parse_name(NameOptions::None);

    FunctionPortListSyntax* port_list = base_.peek_kind() == TokenKind::OpenParenthesis ? parse_function_port_list() : nullptr;
    return make<FunctionPrototypeSyntax>(kw, make_list(specifiers), lifetime, return_type, name, port_list);
}

bool Parser::is_function_name_without_return_type() {
    auto k = base_.peek_kind();
    if (k == TokenKind::NewKeyword) return true;
    if (k == TokenKind::Identifier) {
        // Walk qualified name allowing trailing `::new` or `.method` (interface extern method)
        size_t idx = 1;
        while (true) {
            if (base_.peek_kind_at(idx) == TokenKind::Hash &&
                base_.peek_kind_at(idx + 1) == TokenKind::OpenParenthesis) {
                auto after = scan_balanced_parens(idx + 1);
                if (!after) return false;
                idx = *after;
            }
            if (base_.peek_kind_at(idx) == TokenKind::DoubleColon) {
                idx++;
                auto nk = base_.peek_kind_at(idx);
                if (nk == TokenKind::NewKeyword) {
                    auto next = base_.peek_kind_at(idx + 1);
                    return next == TokenKind::OpenParenthesis || next == TokenKind::Semicolon;
                }
                if (nk != TokenKind::Identifier) return false;
                idx++;
            } else if (base_.peek_kind_at(idx) == TokenKind::Dot &&
                       base_.peek_kind_at(idx + 1) == TokenKind::Identifier) {
                idx += 2;
                break;
            } else {
                break;
            }
        }
        auto next = base_.peek_kind_at(idx);
        return next == TokenKind::OpenParenthesis || next == TokenKind::Semicolon;
    }
    return false;
}

FunctionPortListSyntax* Parser::parse_function_port_list() {
    auto op = base_.expect(TokenKind::OpenParenthesis);
    std::vector<SyntaxElement<FunctionPortBaseSyntax>> ports;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
        if (base_.peek_kind() == TokenKind::DefaultKeyword) {
            ports.emplace_back(make<DefaultFunctionPortSyntax>(base_.consume()));
        } else {
            auto attrs = parse_attributes();
            auto const_kw = base_.consume_if_or_empty(TokenKind::ConstKeyword);
            Token dir = SyntaxFacts::is_port_direction(base_.peek_kind()) ? base_.consume() : Token::empty();
            auto static_kw = base_.consume_if_or_empty(TokenKind::StaticKeyword);
            auto var_kw = base_.consume_if_or_empty(TokenKind::VarKeyword);
            auto* dt = parse_port_data_type();
            DeclaratorSyntax* decl = nullptr;
            auto pk = base_.peek_kind();
            if ((dt->kind != SyntaxKind::ImplicitType || !dir.is_empty() || !var_kw.is_empty() || !const_kw.is_empty()) &&
                (pk == TokenKind::Comma || pk == TokenKind::CloseParenthesis ||
                 pk == TokenKind::Equals || pk == TokenKind::OpenBracket)) {
                // IEEE 1800 §8.20 / §13.5 / §35.5.4: unnamed formal argument in prototype/DPI/modport
                auto dims = parse_variable_dimensions();
                EqualsValueClauseSyntax* init = base_.peek_kind() == TokenKind::Equals ? parse_equals_value_clause() : nullptr;
                decl = make<DeclaratorSyntax>(Token::empty(), dims, init);
            } else {
                decl = parse_declarator();
            }
            ports.emplace_back(make<FunctionPortSyntax>(attrs, const_kw, dir, static_kw, var_kw, dt, decl));
        }
        if (auto comma = base_.consume_if(TokenKind::Comma)) ports.emplace_back(*comma);
        else break;
    }
    auto cp = base_.expect(TokenKind::CloseParenthesis);
    return make<FunctionPortListSyntax>(op, make_sep_list(ports), cp);
}

// --- Classes & Constraints ---

ClassDeclarationSyntax* Parser::parse_class_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    Token virtual_or_interface = (base_.peek_kind() == TokenKind::VirtualKeyword || base_.peek_kind() == TokenKind::InterfaceKeyword)
        ? base_.consume()
        : Token::empty();
    auto class_kw = base_.expect(TokenKind::ClassKeyword);
    ClassSpecifierSyntax* final_spec = nullptr;
    if (base_.peek_kind() == TokenKind::Colon) {
        auto colon = base_.consume();
        auto spec = base_.consume();
        final_spec = make<ClassSpecifierSyntax>(colon, spec);
    } else if (base_.peek_kind() == TokenKind::StaticKeyword || base_.peek_kind() == TokenKind::AutomaticKeyword) {
        // IEEE 1800-2017 §8.3 optional class lifetime
        final_spec = make<ClassSpecifierSyntax>(Token::empty(), base_.consume());
    }
    auto name = base_.expect(TokenKind::Identifier);
    meta_.class_names.emplace_back(name.value_text());

    ParameterPortListSyntax* parameters = base_.peek_kind() == TokenKind::Hash ? parse_parameter_port_list() : nullptr;

    ExtendsClauseSyntax* extends_clause = nullptr;
    ImplementsClauseSyntax* implements_clause = nullptr;
    if (virtual_or_interface.kind == TokenKind::InterfaceKeyword && base_.peek_kind() == TokenKind::ExtendsKeyword) {
        // IEEE 1800 §8.26: interface class may extend multiple interface classes
        auto ekw = base_.consume();
        std::vector<SyntaxElement<NameSyntax>> bases;
        while (true) {
            bases.emplace_back(parse_name(NameOptions::IsType));
            if (auto comma = base_.consume_if(TokenKind::Comma)) bases.emplace_back(*comma);
            else break;
        }
        implements_clause = make<ImplementsClauseSyntax>(ekw, make_sep_list(bases));
    } else if (base_.peek_kind() == TokenKind::ExtendsKeyword) {
        auto ekw = base_.consume();
        auto* base_name = parse_name(NameOptions::IsType);
        ArgumentListSyntax* args = nullptr;
        DefaultExtendsClauseArgSyntax* defaulted = nullptr;
        if (base_.peek_kind() == TokenKind::OpenParenthesis) {
            if (base_.peek_kind_at(1) == TokenKind::DefaultKeyword && base_.peek_kind_at(2) == TokenKind::CloseParenthesis) {
                auto op = base_.consume();
                auto def_kw = base_.consume();
                auto cp = base_.consume();
                defaulted = make<DefaultExtendsClauseArgSyntax>(op, def_kw, cp);
            } else {
                args = parse_argument_list();
            }
        }
        extends_clause = make<ExtendsClauseSyntax>(ekw, base_name, args, defaulted);
    }

    if (!implements_clause && base_.peek_kind() == TokenKind::ImplementsKeyword) {
        auto ikw = base_.consume();
        std::vector<SyntaxElement<NameSyntax>> ifaces;
        while (true) {
            ifaces.emplace_back(parse_name(NameOptions::IsType));
            if (auto comma = base_.consume_if(TokenKind::Comma)) ifaces.emplace_back(*comma);
            else break;
        }
        implements_clause = make<ImplementsClauseSyntax>(ikw, make_sep_list(ifaces));
    }

    auto semi = base_.expect(TokenKind::Semicolon);
    std::vector<MemberSyntax*> items;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndClassKeyword) {
        auto before = base_.peek().location;
        if (auto* item = parse_class_item()) {
            items.push_back(item);
        } else {
            base_.add_diag(DiagCode::ExpectedMember, base_.peek().location);
            base_.skip_token();
        }
        if (base_.peek().location == before) {
            base_.skip_token();
        }
    }
    auto end_class = base_.expect(TokenKind::EndClassKeyword);
    auto* end_block_name = parse_named_block_clause();
    return make<ClassDeclarationSyntax>(
        attributes, virtual_or_interface, class_kw, final_spec, name, parameters,
        extends_clause, implements_clause, semi, make_list(items), end_class, end_block_name);
}

MemberSyntax* Parser::parse_class_item() {
    auto attributes = parse_attributes();
    if (base_.peek_kind() == TokenKind::EndClassKeyword || base_.is_at_end())
        return nullptr;
    if (base_.peek_kind() == TokenKind::Semicolon)
        return make<EmptyMemberSyntax>(attributes, TokenList::empty_list(), base_.consume());

    // Handle `virtual class` / `interface class` nested class declarations (IEEE 1800-2023 §8.26)
    if ((base_.peek_kind() == TokenKind::InterfaceKeyword || base_.peek_kind() == TokenKind::VirtualKeyword) &&
        base_.peek_kind_at(1) == TokenKind::ClassKeyword) {
        return parse_class_declaration(attributes);
    }

    std::vector<Token> quals;
    while (SyntaxFacts::is_member_qualifier(base_.peek_kind())) {
        if (base_.peek_kind() == TokenKind::VirtualKeyword) {
            auto next = base_.peek_kind_at(1);
            if (next != TokenKind::FunctionKeyword && next != TokenKind::TaskKeyword &&
                next != TokenKind::ClassKeyword && next != TokenKind::PureKeyword &&
                next != TokenKind::ExternKeyword && next != TokenKind::LocalKeyword &&
                next != TokenKind::ProtectedKeyword && next != TokenKind::StaticKeyword) {
                break;
            }
        }
        quals.push_back(base_.consume());
    }

    auto qualifiers = make_token_list(quals);
    bool is_extern_or_pure = std::any_of(quals.begin(), quals.end(), [](const Token& q) {
        return q.kind == TokenKind::ExternKeyword || q.kind == TokenKind::PureKeyword;
    });

    switch (base_.peek_kind()) {
        case TokenKind::FunctionKeyword:
        case TokenKind::TaskKeyword:
            if (is_extern_or_pure) {
                auto* proto = parse_function_prototype();
                auto semi = base_.expect(TokenKind::Semicolon);
                return make<ClassMethodPrototypeSyntax>(attributes, qualifiers, proto, semi);
            }
            return make<ClassMethodDeclarationSyntax>(
                attributes, qualifiers, parse_function_declaration(SyntaxList<AttributeInstanceSyntax>::empty_list()));
        case TokenKind::ConstraintKeyword:
            return parse_constraint_declaration(attributes, qualifiers);
        case TokenKind::TypedefKeyword:
            return parse_typedef_declaration(attributes);
        case TokenKind::ParameterKeyword:
        case TokenKind::LocalParamKeyword:
            return parse_parameter_declaration_statement(attributes);
        case TokenKind::CoverGroupKeyword:
            return parse_covergroup_declaration(attributes);
        case TokenKind::InterfaceKeyword:
            if (base_.peek_kind_at(1) == TokenKind::ClassKeyword)
                return parse_class_declaration(attributes);
            return make<ClassPropertyDeclarationSyntax>(
                attributes, qualifiers, parse_data_declaration(SyntaxList<AttributeInstanceSyntax>::empty_list()));
        case TokenKind::ClassKeyword:
            return parse_class_declaration(attributes);
        default:
            return make<ClassPropertyDeclarationSyntax>(
                attributes, qualifiers, parse_data_declaration(SyntaxList<AttributeInstanceSyntax>::empty_list()));
    }
}

MemberSyntax* Parser::parse_constraint_declaration(SyntaxList<AttributeInstanceSyntax> attributes, TokenList qualifiers) {
    auto kw = base_.expect(TokenKind::ConstraintKeyword);
    std::vector<ClassSpecifierSyntax*> specs;
    while (base_.peek_kind() == TokenKind::Colon) {
        auto colon = base_.consume();
        auto spec = base_.consume();
        specs.push_back(make<ClassSpecifierSyntax>(colon, spec));
    }
    auto* name = parse_name();
    if (base_.peek_kind() == TokenKind::Semicolon) {
        auto semi = base_.consume();
        return make<ConstraintPrototypeSyntax>(attributes, qualifiers, kw, make_list(specs), name, semi);
    }
    auto* block = parse_constraint_block();
    return make<ConstraintDeclarationSyntax>(attributes, qualifiers, kw, make_list(specs), name, block);
}

ConstraintBlockSyntax* Parser::parse_constraint_block() {
    auto ob = base_.expect(TokenKind::OpenBrace);
    std::vector<ConstraintItemSyntax*> items;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseBrace) {
        const auto before = base_.consumed_count();
        items.push_back(parse_constraint_item());
        // A missing expression and semicolon may both be synthetic.
        if (before == base_.consumed_count()) base_.skip_token();
    }
    auto cb = base_.expect(TokenKind::CloseBrace);
    return make<ConstraintBlockSyntax>(ob, make_list(items), cb);
}

ConstraintItemSyntax* Parser::parse_constraint_item() {
    // A constraint set contains terminated items. A concatenation
    // closes before its expression's semicolon. Balance nested braces.
    if (base_.peek_kind() == TokenKind::OpenBrace) {
        size_t depth = 1;
        for (size_t i = 1; depth; ++i) {
            auto kind = base_.peek_kind_at(i);
            if (kind == TokenKind::EndOfFile || kind == TokenKind::Semicolon ||
                (i == 1 && kind == TokenKind::CloseBrace)) return parse_constraint_block();
            if (kind == TokenKind::OpenBrace) ++depth;
            if (kind == TokenKind::CloseBrace) --depth;
        }
    }
    switch (base_.peek_kind()) {
        case TokenKind::SolveKeyword: {
            auto solve = base_.consume();
            auto before_exprs = parse_expression_list(TokenKind::BeforeKeyword);
            auto before_kw = base_.expect(TokenKind::BeforeKeyword);
            auto after_exprs = parse_expression_list(TokenKind::Semicolon);
            auto semi = base_.expect(TokenKind::Semicolon);
            return make<SolveBeforeConstraintSyntax>(solve, before_exprs, before_kw, after_exprs, semi);
        }
        case TokenKind::UniqueKeyword: {
            auto uniq = base_.consume();
            auto* ranges = parse_range_list();
            auto semi = base_.expect(TokenKind::Semicolon);
            return make<UniquenessConstraintSyntax>(uniq, ranges, semi);
        }
        case TokenKind::DisableKeyword: {
            auto dis = base_.consume();
            auto soft = base_.expect(TokenKind::SoftKeyword);
            auto* name = parse_expression();
            auto semi = base_.expect(TokenKind::Semicolon);
            return make<DisableConstraintSyntax>(dis, soft, name, semi);
        }
        case TokenKind::IfKeyword: {
            auto if_kw = base_.consume();
            auto op = base_.expect(TokenKind::OpenParenthesis);
            auto* cond = parse_expression();
            auto cp = base_.expect(TokenKind::CloseParenthesis);
            auto* cons = parse_constraint_item();
            ElseConstraintClauseSyntax* else_clause = nullptr;
            if (base_.peek_kind() == TokenKind::ElseKeyword) {
                auto else_kw = base_.consume();
                auto* item = parse_constraint_item();
                else_clause = make<ElseConstraintClauseSyntax>(else_kw, item);
            }
            return make<ConditionalConstraintSyntax>(if_kw, op, cond, cp, cons, else_clause);
        }
        case TokenKind::ForeachKeyword: {
            auto kw = base_.consume();
            auto* list = parse_foreach_loop_list();
            auto* item = parse_constraint_item();
            return make<LoopConstraintSyntax>(kw, list, item);
        }
        default: {
            auto soft = base_.consume_if_or_empty(TokenKind::SoftKeyword);
            ExprOptions c_opts;
            c_opts.in_constraint = soft.is_empty();
            auto* expr = parse_sub_expression(c_opts, 0);
            if (soft.is_empty() && base_.peek_kind() == TokenKind::MinusArrow) {
                auto arrow = base_.consume();
                auto* cons = parse_constraint_item();
                return make<ImplicationConstraintSyntax>(expr, arrow, cons);
            }
            auto semi = base_.expect(TokenKind::Semicolon);
            return make<ExpressionConstraintSyntax>(soft, expr, semi);
        }
    }
}

// --- Modport, Clocking, Covergroup ---

ModportDeclarationSyntax* Parser::parse_modport_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::ModPortKeyword);
    std::vector<SyntaxElement<ModportItemSyntax>> items;
    while (true) {
        auto name = base_.expect(TokenKind::Identifier);
        auto op = base_.expect(TokenKind::OpenParenthesis);
        std::vector<SyntaxElement<MemberSyntax>> ports;
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
            auto port_attrs = parse_attributes();
            switch (base_.peek_kind()) {
                case TokenKind::ClockingKeyword: {
                    auto clk = base_.consume();
                    auto cname = base_.expect(TokenKind::Identifier);
                    ports.emplace_back(make<ModportClockingPortSyntax>(port_attrs, clk, cname));
                    break;
                }
                case TokenKind::ImportKeyword:
                case TokenKind::ExportKeyword: {
                    auto ie = base_.consume();
                    std::vector<SyntaxElement<ModportPortSyntax>> sub_ports;
                    while (true) {
                        if (base_.peek_kind() == TokenKind::FunctionKeyword || base_.peek_kind() == TokenKind::TaskKeyword)
                            sub_ports.emplace_back(make<ModportSubroutinePortSyntax>(parse_function_prototype()));
                        else
                            sub_ports.emplace_back(make<ModportNamedPortSyntax>(base_.expect(TokenKind::Identifier)));
                        if (base_.peek_kind() == TokenKind::Comma && !SyntaxFacts::is_possible_modport_port(base_.peek_kind_at(1)))
                            sub_ports.emplace_back(base_.consume());
                        else break;
                    }
                    ports.emplace_back(make<ModportSubroutinePortListSyntax>(port_attrs, ie, make_sep_list(sub_ports)));
                    break;
                }
                default: {
                    auto dir = base_.consume();
                    std::vector<SyntaxElement<ModportPortSyntax>> simple_ports;
                    while (true) {
                        if (base_.peek_kind() == TokenKind::Dot) {
                            auto dot = base_.consume();
                            auto pname = base_.expect(TokenKind::Identifier);
                            auto op2 = base_.expect(TokenKind::OpenParenthesis);
                            ExpressionSyntax* expr = base_.peek_kind() == TokenKind::CloseParenthesis ? nullptr : parse_expression();
                            auto cp2 = base_.expect(TokenKind::CloseParenthesis);
                            simple_ports.emplace_back(make<ModportExplicitPortSyntax>(dot, pname, op2, expr, cp2));
                        } else {
                            simple_ports.emplace_back(make<ModportNamedPortSyntax>(base_.expect(TokenKind::Identifier)));
                        }
                        if (base_.peek_kind() == TokenKind::Comma && !SyntaxFacts::is_possible_modport_port(base_.peek_kind_at(1)))
                            simple_ports.emplace_back(base_.consume());
                        else break;
                    }
                    ports.emplace_back(make<ModportSimplePortListSyntax>(port_attrs, dir, make_sep_list(simple_ports)));
                    break;
                }
            }
            if (auto comma = base_.consume_if(TokenKind::Comma)) ports.emplace_back(*comma);
            else break;
        }
        auto cp = base_.expect(TokenKind::CloseParenthesis);
        auto* port_list = make<AnsiPortListSyntax>(op, make_sep_list(ports), cp);
        items.emplace_back(make<ModportItemSyntax>(name, port_list));
        if (auto comma2 = base_.consume_if(TokenKind::Comma)) items.emplace_back(*comma2);
        else break;
    }
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<ModportDeclarationSyntax>(attributes, kw, make_sep_list(items), semi);
}

ClockingDeclarationSyntax* Parser::parse_clocking_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    Token global_or_default = (base_.peek_kind() == TokenKind::GlobalKeyword || base_.peek_kind() == TokenKind::DefaultKeyword)
        ? base_.consume()
        : Token::empty();
    auto clocking = base_.expect(TokenKind::ClockingKeyword);
    auto block_name = base_.consume_if_or_empty(TokenKind::Identifier);
    auto at = base_.expect(TokenKind::At);
    EventExpressionSyntax* ev = nullptr;
    if (base_.peek_kind() == TokenKind::OpenParenthesis) {
        auto op = base_.consume();
        auto* inner = parse_event_expression();
        auto cp = base_.expect(TokenKind::CloseParenthesis);
        ev = make<ParenthesizedEventExpressionSyntax>(op, inner, cp);
    } else {
        ev = parse_event_expression();
    }
    auto semi = base_.expect(TokenKind::Semicolon);
    std::vector<MemberSyntax*> items;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndClockingKeyword) {
        switch (base_.peek_kind()) {
            case TokenKind::DefaultKeyword: {
                auto def_kw = base_.consume();
                auto* dir = parse_clocking_direction();
                auto s = base_.expect(TokenKind::Semicolon);
                items.push_back(make<DefaultSkewItemSyntax>(SyntaxList<AttributeInstanceSyntax>::empty_list(), def_kw, dir, s));
                break;
            }
            case TokenKind::InputKeyword:
            case TokenKind::OutputKeyword:
            case TokenKind::InOutKeyword: {
                auto* dir = parse_clocking_direction();
                std::vector<SyntaxElement<AttributeSpecSyntax>> decls;
                while (true) {
                    auto name = base_.expect(TokenKind::Identifier);
                    EqualsValueClauseSyntax* val = base_.peek_kind() == TokenKind::Equals ? parse_equals_value_clause() : nullptr;
                    decls.emplace_back(make<AttributeSpecSyntax>(name, val));
                    if (auto comma = base_.consume_if(TokenKind::Comma)) decls.emplace_back(*comma);
                    else break;
                }
                auto s = base_.expect(TokenKind::Semicolon);
                items.push_back(make<ClockingItemSyntax>(
                    SyntaxList<AttributeInstanceSyntax>::empty_list(), dir, make_sep_list(decls), s));
                break;
            }
            default:
                if (auto* m = parse_member()) items.push_back(m);
                else base_.skip_token();
                break;
        }
    }
    auto end_clocking = base_.expect(TokenKind::EndClockingKeyword);
    auto* end_block_name = parse_named_block_clause();
    return make<ClockingDeclarationSyntax>(
        attributes, global_or_default, clocking, block_name, at, ev, semi,
        make_list(items), end_clocking, end_block_name);
}

ClockingDirectionSyntax* Parser::parse_clocking_direction() {
    if (base_.peek_kind() == TokenKind::InOutKeyword)
        return make<ClockingDirectionSyntax>(base_.consume(), nullptr, Token::empty(), nullptr);
    Token input = Token::empty();
    Token output = Token::empty();
    ClockingSkewSyntax* input_skew = nullptr;
    ClockingSkewSyntax* output_skew = nullptr;
    if (base_.peek_kind() == TokenKind::InputKeyword) {
        input = base_.consume();
        input_skew = parse_clocking_skew();
    }
    if (base_.peek_kind() == TokenKind::OutputKeyword) {
        output = base_.consume();
        output_skew = parse_clocking_skew();
    }
    return make<ClockingDirectionSyntax>(input, input_skew, output, output_skew);
}

ClockingSkewSyntax* Parser::parse_clocking_skew() {
    auto k = base_.peek_kind();
    Token edge = (k == TokenKind::PosEdgeKeyword || k == TokenKind::NegEdgeKeyword || k == TokenKind::EdgeKeyword)
        ? base_.consume()
        : Token::empty();
    TimingControlSyntax* delay = base_.peek_kind() == TokenKind::Hash ? parse_timing_control() : nullptr;
    if (edge.is_empty() && delay == nullptr) return nullptr;
    return make<ClockingSkewSyntax>(edge, delay);
}

CovergroupDeclarationSyntax* Parser::parse_covergroup_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto cg = base_.expect(TokenKind::CoverGroupKeyword);
    auto extends_kw = base_.consume_if_or_empty(TokenKind::ExtendsKeyword);
    auto name = base_.expect(TokenKind::Identifier);
    FunctionPortListSyntax* port_list = base_.peek_kind() == TokenKind::OpenParenthesis ? parse_function_port_list() : nullptr;
    SyntaxNode* ev = nullptr;
    if (base_.peek_kind() == TokenKind::At) {
        ev = parse_event_control();
    } else if (base_.peek_kind() == TokenKind::WithKeyword) {
        auto with = base_.consume();
        auto fn = base_.expect(TokenKind::FunctionKeyword);
        auto sample = base_.expect(TokenKind::Identifier);
        FunctionPortListSyntax* pl = base_.peek_kind() == TokenKind::OpenParenthesis ? parse_function_port_list() : nullptr;
        ev = make<WithFunctionSampleSyntax>(with, fn, sample, pl);
    } else if (base_.peek_kind() == TokenKind::DoubleAt) {
        // IEEE 1800 §19.3: `@@(begin foo or end bar)` block event expression
        auto da = base_.consume();
        auto op = base_.expect(TokenKind::OpenParenthesis);
        auto parse_primary_block_ev = [&]() -> BlockEventExpressionSyntax* {
            Token bkw = (base_.peek_kind() == TokenKind::BeginKeyword || base_.peek_kind() == TokenKind::EndKeyword)
                ? base_.consume() : base_.expect(TokenKind::BeginKeyword);
            return make<PrimaryBlockEventExpressionSyntax>(bkw, parse_name());
        };
        BlockEventExpressionSyntax* be = parse_primary_block_ev();
        while (base_.peek_kind() == TokenKind::OrKeyword) {
            auto okw = base_.consume();
            be = make<BinaryBlockEventExpressionSyntax>(be, okw, parse_primary_block_ev());
        }
        auto cp = base_.expect(TokenKind::CloseParenthesis);
        ev = make<BlockCoverageEventSyntax>(da, op, be, cp);
    }
    auto semi = base_.expect(TokenKind::Semicolon);
    std::vector<MemberSyntax*> members;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndGroupKeyword) {
        auto before = base_.peek().location;
        auto m_attrs = parse_attributes();
        if (base_.peek_kind() == TokenKind::Semicolon) {
            members.push_back(make<EmptyMemberSyntax>(m_attrs, TokenList::empty_list(), base_.consume()));
            continue;
        }
        if (base_.peek_kind() == TokenKind::FunctionKeyword || base_.peek_kind() == TokenKind::TaskKeyword) {
            members.push_back(parse_function_declaration(m_attrs));
            continue;
        }
        if (base_.peek_kind() == TokenKind::TypedefKeyword) {
            members.push_back(parse_typedef_declaration(m_attrs));
            continue;
        }
        // Check for typed coverpoint: `<data_type> <label>: coverpoint <expr>`
        bool has_cp_type = false;
        if (base_.peek_kind() != TokenKind::CoverPointKeyword && base_.peek_kind() != TokenKind::CrossKeyword &&
            !(base_.peek_kind() == TokenKind::Identifier && base_.peek_kind_at(1) == TokenKind::Colon)) {
            if (SyntaxFacts::is_possible_data_type(base_.peek_kind()) &&
                base_.peek_kind() != TokenKind::Identifier) {
                has_cp_type = true;
            } else if (base_.peek_kind() == TokenKind::Identifier && base_.peek_kind_at(1) == TokenKind::Identifier &&
                       base_.peek_kind_at(2) == TokenKind::Colon) {
                has_cp_type = true;
            }
        }
        if (has_cp_type) {
            auto* dt = parse_data_type(false);
            auto* label = parse_named_label();
            if (base_.peek_kind() == TokenKind::CoverPointKeyword) {
                members.push_back(parse_coverpoint(m_attrs, dt, label));
            } else {
                auto* expr = parse_expression_or_assignment();
                auto s = base_.expect(TokenKind::Semicolon);
                members.push_back(make<CoverageOptionSyntax>(m_attrs, expr, s));
            }
            if (base_.peek().location == before) base_.skip_token();
            continue;
        }
        auto* label = parse_named_label();
        switch (base_.peek_kind()) {
            case TokenKind::CoverPointKeyword:
                members.push_back(parse_coverpoint(m_attrs, nullptr, label));
                break;
            case TokenKind::CrossKeyword:
                members.push_back(parse_cover_cross(m_attrs, label));
                break;
            default: {
                auto* expr = parse_expression_or_assignment();
                auto s = base_.expect(TokenKind::Semicolon);
                members.push_back(make<CoverageOptionSyntax>(m_attrs, expr, s));
                break;
            }
        }
        if (base_.peek().location == before) base_.skip_token();
    }
    auto endgroup = base_.expect(TokenKind::EndGroupKeyword);
    auto* end_block_name = parse_named_block_clause();
    return make<CovergroupDeclarationSyntax>(
        attributes, cg, extends_kw, name, port_list, ev, semi,
        make_list(members), endgroup, end_block_name);
}

CoverpointSyntax* Parser::parse_coverpoint(SyntaxList<AttributeInstanceSyntax> attributes, DataTypeSyntax* dt, NamedLabelSyntax* label) {
    auto cp = base_.expect(TokenKind::CoverPointKeyword);
    auto* expr = parse_expression();
    auto* iff = parse_coverage_iff_clause();
    Token ob = Token::empty();
    Token cb = Token::empty();
    Token empty_semi = Token::empty();
    SyntaxList<MemberSyntax> members = SyntaxList<MemberSyntax>::empty_list();
    if (base_.peek_kind() == TokenKind::OpenBrace) {
        ob = base_.consume();
        std::vector<MemberSyntax*> ms;
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseBrace) {
            auto before = base_.peek().location;
            ms.push_back(parse_coverage_bins_or_option(false));
            if (base_.peek().location == before) base_.skip_token();
        }
        cb = base_.expect(TokenKind::CloseBrace);
        members = make_list(ms);
    } else {
        empty_semi = base_.expect(TokenKind::Semicolon);
    }
    if (!dt) dt = make<ImplicitTypeSyntax>(Token::empty(), SyntaxList<VariableDimensionSyntax>::empty_list(), Token::empty());
    return make<CoverpointSyntax>(attributes, dt, label, cp, expr, iff, ob, members, cb, empty_semi);
}

CoverCrossSyntax* Parser::parse_cover_cross(SyntaxList<AttributeInstanceSyntax> attributes, NamedLabelSyntax* label) {
    auto cross = base_.expect(TokenKind::CrossKeyword);
    std::vector<SyntaxElement<NameSyntax>> items;
    while (true) {
        items.emplace_back(parse_name());
        if (auto comma = base_.consume_if(TokenKind::Comma)) items.emplace_back(*comma);
        else break;
    }
    auto* iff = parse_coverage_iff_clause();
    Token ob = Token::empty();
    Token cb = Token::empty();
    Token empty_semi = Token::empty();
    SyntaxList<MemberSyntax> members = SyntaxList<MemberSyntax>::empty_list();
    if (base_.peek_kind() == TokenKind::OpenBrace) {
        ob = base_.consume();
        std::vector<MemberSyntax*> ms;
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseBrace) {
            auto before = base_.peek().location;
            ms.push_back(parse_coverage_bins_or_option(true));
            if (base_.peek().location == before) base_.skip_token();
        }
        cb = base_.expect(TokenKind::CloseBrace);
        members = make_list(ms);
    } else {
        empty_semi = base_.expect(TokenKind::Semicolon);
    }
    return make<CoverCrossSyntax>(attributes, label, cross, make_sep_list(items), iff, ob, members, cb, empty_semi);
}

CoverageIffClauseSyntax* Parser::parse_coverage_iff_clause() {
    if (base_.peek_kind() != TokenKind::IffKeyword) return nullptr;
    auto iff = base_.consume();
    auto op = base_.expect(TokenKind::OpenParenthesis);
    auto* expr = parse_expression();
    auto cp = base_.expect(TokenKind::CloseParenthesis);
    return make<CoverageIffClauseSyntax>(iff, op, expr, cp);
}

TransListCoverageBinInitializerSyntax* Parser::parse_trans_list() {
    auto is_trans_repeat_start = [&]() {
        if (base_.peek_kind() != TokenKind::OpenBracket) return false;
        auto k1 = base_.peek_kind_at(1);
        return k1 == TokenKind::Star || k1 == TokenKind::MinusArrow || k1 == TokenKind::Equals;
    };
    std::vector<SyntaxElement<TransSetSyntax>> sets;
    while (base_.peek_kind() == TokenKind::OpenParenthesis) {
        auto op = base_.consume();
        std::vector<SyntaxElement<TransRangeSyntax>> ranges;
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
            std::vector<SyntaxElement<ExpressionSyntax>> items;
            while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis &&
                   base_.peek_kind() != TokenKind::EqualsArrow && !is_trans_repeat_start()) {
                items.emplace_back(parse_value_range_element());
                if (auto comma = base_.consume_if(TokenKind::Comma)) items.emplace_back(*comma);
                else break;
            }
            TransRepeatRangeSyntax* rep = nullptr;
            if (is_trans_repeat_start()) {
                auto ob = base_.consume();
                auto spec = base_.consume(); // *, ->, =
                SelectorSyntax* sel = base_.peek_kind() == TokenKind::CloseBracket ? nullptr : parse_selector();
                auto cb = base_.expect(TokenKind::CloseBracket);
                rep = make<TransRepeatRangeSyntax>(ob, spec, sel, cb);
            }
            ranges.emplace_back(make<TransRangeSyntax>(make_sep_list(items), rep));
            if (auto arr = base_.consume_if(TokenKind::EqualsArrow)) ranges.emplace_back(*arr);
            else break;
        }
        auto cp = base_.expect(TokenKind::CloseParenthesis);
        sets.emplace_back(make<TransSetSyntax>(op, make_sep_list(ranges), cp));
        if (auto comma = base_.consume_if(TokenKind::Comma)) sets.emplace_back(*comma);
        else break;
    }
    return make<TransListCoverageBinInitializerSyntax>(make_sep_list(sets));
}

BinsSelectExpressionSyntax* Parser::parse_bins_select_expr() {
    auto* left = parse_bins_select_primary();
    while (base_.peek_kind() == TokenKind::DoubleAnd || base_.peek_kind() == TokenKind::DoubleOr) {
        auto op = base_.consume();
        auto* right = parse_bins_select_primary();
        left = make<BinaryBinsSelectExprSyntax>(left, op, right);
    }
    return left;
}

BinsSelectExpressionSyntax* Parser::parse_bins_select_primary() {
    BinsSelectExpressionSyntax* expr = nullptr;
    if (base_.peek_kind() == TokenKind::Exclamation && base_.peek_kind_at(1) == TokenKind::BinsOfKeyword) {
        auto bang = base_.consume();
        auto* cond = static_cast<BinsSelectConditionExprSyntax*>(parse_bins_select_primary());
        expr = make<UnaryBinsSelectExprSyntax>(bang, cond);
    } else if (base_.peek_kind() == TokenKind::Exclamation && base_.peek_kind_at(1) == TokenKind::OpenParenthesis) {
        auto bang = base_.consume();
        auto op = base_.consume();
        auto* inner = parse_bins_select_expr();
        auto cp = base_.expect(TokenKind::CloseParenthesis);
        expr = make<ParenthesizedBinsSelectExprSyntax>(op, inner, cp);
        (void)bang;
    } else if (base_.peek_kind() == TokenKind::BinsOfKeyword) {
        auto bo = base_.consume();
        auto op = base_.expect(TokenKind::OpenParenthesis);
        auto* nm = parse_name();
        auto cp = base_.expect(TokenKind::CloseParenthesis);
        IntersectClauseSyntax* ic = nullptr;
        if (base_.peek_kind() == TokenKind::IntersectKeyword) {
            auto ikw = base_.consume();
            auto* rl = parse_range_list();
            ic = make<IntersectClauseSyntax>(ikw, rl);
        }
        expr = make<BinsSelectConditionExprSyntax>(bo, op, nm, cp, ic);
    } else if (base_.peek_kind() == TokenKind::OpenParenthesis) {
        auto op = base_.consume();
        auto* inner = parse_bins_select_expr();
        auto cp = base_.expect(TokenKind::CloseParenthesis);
        expr = make<ParenthesizedBinsSelectExprSyntax>(op, inner, cp);
    } else {
        auto* e = parse_sub_expression({}, 4);
        auto* mc = parse_matches_clause();
        expr = make<SimpleBinsSelectExprSyntax>(e, mc);
    }
    if (base_.peek_kind() == TokenKind::WithKeyword) {
        auto wkw = base_.consume();
        auto op = base_.expect(TokenKind::OpenParenthesis);
        auto* filter = parse_expression();
        auto cp = base_.expect(TokenKind::CloseParenthesis);
        auto* mc = parse_matches_clause();
        expr = make<BinSelectWithFilterExprSyntax>(expr, wkw, op, filter, cp, mc);
    }
    return expr;
}

MemberSyntax* Parser::parse_coverage_bins_or_option(bool in_cross) {
    auto attributes = parse_attributes();
    if (base_.peek_kind() == TokenKind::Semicolon)
        return make<EmptyMemberSyntax>(attributes, TokenList::empty_list(), base_.consume());
    if (base_.peek_kind() == TokenKind::FunctionKeyword || base_.peek_kind() == TokenKind::TaskKeyword)
        return parse_function_declaration(attributes);
    if (base_.peek_kind() == TokenKind::TypedefKeyword)
        return parse_typedef_declaration(attributes);

    auto wildcard = base_.consume_if_or_empty(TokenKind::WildcardKeyword);
    auto k = base_.peek_kind();
    if (k == TokenKind::BinsKeyword || k == TokenKind::IllegalBinsKeyword || k == TokenKind::IgnoreBinsKeyword) {
        auto kw = base_.consume();
        auto name = base_.expect(TokenKind::Identifier);
        CoverageBinsArraySizeSyntax* size = nullptr;
        if (base_.peek_kind() == TokenKind::OpenBracket) {
            auto ob = base_.consume();
            ExpressionSyntax* e = base_.peek_kind() == TokenKind::CloseBracket ? nullptr : parse_expression();
            auto cb = base_.expect(TokenKind::CloseBracket);
            size = make<CoverageBinsArraySizeSyntax>(ob, e, cb);
        }
        auto eq = base_.expect(TokenKind::Equals);
        if (in_cross && wildcard.is_empty() && size == nullptr &&
            base_.peek_kind() != TokenKind::DefaultKeyword) {
            auto* sel = parse_bins_select_expr();
            auto* iff = parse_coverage_iff_clause();
            auto semi = base_.expect(TokenKind::Semicolon);
            return make<BinsSelectionSyntax>(attributes, kw, name, eq, sel, iff, semi);
        }
        CoverageBinInitializerSyntax* init = nullptr;
        if (base_.peek_kind() == TokenKind::DefaultKeyword) {
            auto def_kw = base_.consume();
            auto seq_kw = base_.consume_if_or_empty(TokenKind::SequenceKeyword);
            init = make<DefaultCoverageBinInitializerSyntax>(def_kw, seq_kw);
        } else if (base_.peek_kind() == TokenKind::OpenBrace) {
            auto* ranges = parse_range_list();
            WithClauseSyntax* with_clause = nullptr;
            if (base_.peek_kind() == TokenKind::WithKeyword) {
                auto with_kw = base_.consume();
                auto op = base_.expect(TokenKind::OpenParenthesis);
                auto* expr = parse_expression();
                auto cp = base_.expect(TokenKind::CloseParenthesis);
                with_clause = make<WithClauseSyntax>(with_kw, op, expr, cp);
            }
            init = make<RangeCoverageBinInitializerSyntax>(ranges, with_clause);
        } else if (base_.peek_kind() == TokenKind::OpenParenthesis) {
            init = parse_trans_list();
        } else if (base_.peek_kind() == TokenKind::Identifier && base_.peek_kind_at(1) == TokenKind::WithKeyword) {
            auto id = base_.consume();
            auto with_kw = base_.consume();
            auto op = base_.expect(TokenKind::OpenParenthesis);
            auto* expr = parse_expression();
            auto cp = base_.expect(TokenKind::CloseParenthesis);
            init = make<IdWithExprCoverageBinInitializerSyntax>(id, make<WithClauseSyntax>(with_kw, op, expr, cp));
        } else {
            init = make<ExpressionCoverageBinInitializerSyntax>(parse_expression());
        }
        auto* iff = parse_coverage_iff_clause();
        auto semi = base_.expect(TokenKind::Semicolon);
        return make<CoverageBinsSyntax>(attributes, wildcard, kw, name, size, eq, init, iff, semi);
    }
    auto* expr = parse_expression_or_assignment();
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<CoverageOptionSyntax>(attributes, expr, semi);
}

// --- Assertions, Properties, Sequences, Checkers, Let ---

MemberSyntax* Parser::parse_assertion_member(SyntaxList<AttributeInstanceSyntax> attributes, NamedLabelSyntax* label) {
    auto* stmt = parse_assertion_statement(label, SyntaxList<AttributeInstanceSyntax>::empty_list());
    if (stmt != nullptr) {
        switch (stmt->kind) {
            case SyntaxKind::AssertPropertyStatement:
            case SyntaxKind::AssumePropertyStatement:
            case SyntaxKind::CoverPropertyStatement:
            case SyntaxKind::CoverSequenceStatement:
            case SyntaxKind::RestrictPropertyStatement:
            case SyntaxKind::ExpectPropertyStatement:
                return make<ConcurrentAssertionMemberSyntax>(
                    attributes, static_cast<ConcurrentAssertionStatementSyntax*>(stmt));
            case SyntaxKind::ImmediateAssertStatement:
            case SyntaxKind::ImmediateAssumeStatement:
            case SyntaxKind::ImmediateCoverStatement:
                return make<ImmediateAssertionMemberSyntax>(
                    attributes, static_cast<ImmediateAssertionStatementSyntax*>(stmt));
            default:
                break;
        }
    }
    return make<EmptyMemberSyntax>(attributes, TokenList::empty_list(), Token::create_missing(TokenKind::Semicolon, base_.peek().location));
}

AssertionItemPortListSyntax* Parser::parse_assertion_item_port_list() {
    auto op = base_.expect(TokenKind::OpenParenthesis);
    std::vector<SyntaxElement<AssertionItemPortSyntax>> ports;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
        auto attrs = parse_attributes();
        auto local = base_.consume_if_or_empty(TokenKind::LocalKeyword);
        Token dir = SyntaxFacts::is_port_direction(base_.peek_kind()) ? base_.consume() : Token::empty();
        auto* dt = parse_port_data_type();
        auto name = base_.expect(TokenKind::Identifier);
        auto dims = parse_variable_dimensions();
        EqualsAssertionArgClauseSyntax* def_val = nullptr;
        if (base_.peek_kind() == TokenKind::Equals) {
            auto eq = base_.consume();
            auto* prop = parse_property_expr();
            def_val = make<EqualsAssertionArgClauseSyntax>(eq, prop);
        }
        ports.emplace_back(make<AssertionItemPortSyntax>(attrs, local, dir, dt, name, dims, def_val));
        if (auto comma = base_.consume_if(TokenKind::Comma)) ports.emplace_back(*comma);
        else break;
    }
    auto cp = base_.expect(TokenKind::CloseParenthesis);
    return make<AssertionItemPortListSyntax>(op, make_sep_list(ports), cp);
}

PropertyDeclarationSyntax* Parser::parse_property_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::PropertyKeyword);
    auto name = base_.expect(TokenKind::Identifier);
    AssertionItemPortListSyntax* port_list = base_.peek_kind() == TokenKind::OpenParenthesis ? parse_assertion_item_port_list() : nullptr;
    auto semi = base_.expect(TokenKind::Semicolon);
    auto vars = parse_local_variable_declarations();
    auto* spec = parse_property_spec();
    auto opt_semi = base_.consume_if_or_empty(TokenKind::Semicolon);
    auto end = base_.expect(TokenKind::EndPropertyKeyword);
    auto* block_name = parse_named_block_clause();
    return make<PropertyDeclarationSyntax>(attributes, kw, name, port_list, semi, vars, spec, opt_semi, end, block_name);
}

SequenceDeclarationSyntax* Parser::parse_sequence_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::SequenceKeyword);
    auto name = base_.expect(TokenKind::Identifier);
    AssertionItemPortListSyntax* port_list = base_.peek_kind() == TokenKind::OpenParenthesis ? parse_assertion_item_port_list() : nullptr;
    auto semi = base_.expect(TokenKind::Semicolon);
    auto vars = parse_local_variable_declarations();
    auto* seq_expr = parse_sequence_expr();
    auto opt_semi = base_.consume_if_or_empty(TokenKind::Semicolon);
    auto end = base_.expect(TokenKind::EndSequenceKeyword);
    auto* block_name = parse_named_block_clause();
    return make<SequenceDeclarationSyntax>(attributes, kw, name, port_list, semi, vars, seq_expr, opt_semi, end, block_name);
}

SyntaxList<LocalVariableDeclarationSyntax> Parser::parse_local_variable_declarations() {
    std::vector<LocalVariableDeclarationSyntax*> vars;
    while (is_variable_declaration()) {
        auto var_kw = base_.consume_if_or_empty(TokenKind::VarKeyword);
        auto* dt = parse_data_type(false);
        auto decls = parse_declarators();
        auto semi = base_.expect(TokenKind::Semicolon);
        vars.push_back(make<LocalVariableDeclarationSyntax>(
            SyntaxList<AttributeInstanceSyntax>::empty_list(), var_kw, dt, decls, semi));
    }
    return make_list(vars);
}

CheckerDeclarationSyntax* Parser::parse_checker_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::CheckerKeyword);
    auto name = base_.expect(TokenKind::Identifier);
    AssertionItemPortListSyntax* port_list = base_.peek_kind() == TokenKind::OpenParenthesis ? parse_assertion_item_port_list() : nullptr;
    auto semi = base_.expect(TokenKind::Semicolon);
    std::vector<MemberSyntax*> members;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndCheckerKeyword) {
        if (base_.peek_kind() == TokenKind::RandKeyword) {
            auto rand = base_.consume();
            auto* decl = parse_data_declaration(SyntaxList<AttributeInstanceSyntax>::empty_list());
            members.push_back(make<CheckerDataDeclarationSyntax>(
                SyntaxList<AttributeInstanceSyntax>::empty_list(), rand, decl));
        } else if (auto* m = parse_member()) {
            members.push_back(m);
        } else {
            base_.skip_token();
        }
    }
    auto end = base_.expect(TokenKind::EndCheckerKeyword);
    auto* block_name = parse_named_block_clause();
    return make<CheckerDeclarationSyntax>(attributes, kw, name, port_list, semi, make_list(members), end, block_name);
}

LetDeclarationSyntax* Parser::parse_let_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::LetKeyword);
    auto id = base_.expect(TokenKind::Identifier);
    AssertionItemPortListSyntax* port_list = base_.peek_kind() == TokenKind::OpenParenthesis ? parse_assertion_item_port_list() : nullptr;
    auto eq = base_.expect(TokenKind::Equals);
    auto* expr = parse_expression();
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<LetDeclarationSyntax>(attributes, kw, id, port_list, eq, expr, semi);
}

// --- Miscellaneous Members ---

DPIImportSyntax* Parser::parse_dpi_import(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::ImportKeyword);
    auto spec = base_.expect(TokenKind::StringLiteral);
    Token prop = (base_.peek_kind() == TokenKind::ContextKeyword || base_.peek_kind() == TokenKind::PureKeyword)
        ? base_.consume()
        : Token::empty();
    Token c_id = Token::empty();
    Token eq = Token::empty();
    if (base_.peek_kind() == TokenKind::Identifier && base_.peek_kind_at(1) == TokenKind::Equals) {
        c_id = base_.consume();
        eq = base_.consume();
    }
    auto* proto = parse_function_prototype();
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<DPIImportSyntax>(attributes, kw, spec, prop, c_id, eq, proto, semi);
}

DPIExportSyntax* Parser::parse_dpi_export(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::ExportKeyword);
    auto spec = base_.expect(TokenKind::StringLiteral);
    Token c_id = Token::empty();
    Token eq = Token::empty();
    if (base_.peek_kind() == TokenKind::Identifier && base_.peek_kind_at(1) == TokenKind::Equals) {
        c_id = base_.consume();
        eq = base_.consume();
    }
    auto fn_or_task = (base_.peek_kind() == TokenKind::FunctionKeyword || base_.peek_kind() == TokenKind::TaskKeyword)
        ? base_.consume()
        : base_.expect(TokenKind::FunctionKeyword);
    auto name = base_.expect(TokenKind::Identifier);
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<DPIExportSyntax>(attributes, kw, spec, c_id, eq, fn_or_task, name, semi);
}

TimeUnitsDeclarationSyntax* Parser::parse_time_units_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.consume();
    auto time = base_.expect(TokenKind::TimeLiteral);
    DividerClauseSyntax* div = nullptr;
    if (base_.peek_kind() == TokenKind::Slash) {
        auto slash = base_.consume();
        auto val = base_.expect(TokenKind::TimeLiteral);
        div = make<DividerClauseSyntax>(slash, val);
    }
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<TimeUnitsDeclarationSyntax>(attributes, kw, time, div, semi);
}

DefParamSyntax* Parser::parse_defparam(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::DefParamKeyword);
    std::vector<SyntaxElement<DefParamAssignmentSyntax>> assigns;
    while (true) {
        auto* name = parse_name();
        auto* setter = parse_equals_value_clause(true);
        assigns.emplace_back(make<DefParamAssignmentSyntax>(name, setter));
        if (auto comma = base_.consume_if(TokenKind::Comma)) assigns.emplace_back(*comma);
        else break;
    }
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<DefParamSyntax>(attributes, kw, make_sep_list(assigns), semi);
}

SpecparamDeclarationSyntax* Parser::parse_specparam_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto kw = base_.expect(TokenKind::SpecParamKeyword);
    auto dims = parse_variable_dimensions();
    auto* implicit_type = make<ImplicitTypeSyntax>(Token::empty(), dims, Token::empty());
    std::vector<SyntaxElement<SpecparamDeclaratorSyntax>> decls;
    while (true) {
        auto name = base_.expect(TokenKind::Identifier);
        auto eq = base_.expect(TokenKind::Equals);
        Token op = Token::empty();
        ExpressionSyntax* val1 = nullptr;
        Token comma_val = Token::empty();
        ExpressionSyntax* val2 = nullptr;
        Token cp = Token::empty();
        if (base_.peek_kind() == TokenKind::OpenParenthesis) {
            // Check for `(reject, error)` PATHPULSE$ tuple vs parenthesized expression
            op = base_.consume();
            val1 = parse_min_typ_max_expression();
            if (auto c = base_.consume_if(TokenKind::Comma)) {
                comma_val = *c;
                val2 = parse_min_typ_max_expression();
            }
            cp = base_.expect(TokenKind::CloseParenthesis);
        } else {
            val1 = parse_min_typ_max_expression();
        }
        decls.emplace_back(make<SpecparamDeclaratorSyntax>(
            name, eq, op, val1, comma_val, val2, cp));
        if (auto comma = base_.consume_if(TokenKind::Comma)) decls.emplace_back(*comma);
        else break;
    }
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<SpecparamDeclarationSyntax>(attributes, kw, implicit_type, make_sep_list(decls), semi);
}

BindDirectiveSyntax* Parser::parse_bind_directive(SyntaxList<AttributeInstanceSyntax> attributes) {
    meta_.has_bind_directives = true;
    auto bind = base_.expect(TokenKind::BindKeyword);
    auto* target = parse_name();
    BindTargetListSyntax* target_instances = nullptr;
    if (base_.peek_kind() == TokenKind::Colon) {
        auto colon = base_.consume();
        std::vector<SyntaxElement<NameSyntax>> targets;
        while (true) {
            targets.emplace_back(parse_name());
            if (auto comma = base_.consume_if(TokenKind::Comma)) targets.emplace_back(*comma);
            else break;
        }
        target_instances = make<BindTargetListSyntax>(colon, make_sep_list(targets));
    }
    MemberSyntax* inst = is_scoped_checker_instantiation(0)
        ? static_cast<MemberSyntax*>(parse_checker_instantiation(SyntaxList<AttributeInstanceSyntax>::empty_list()))
        : static_cast<MemberSyntax*>(parse_hierarchy_instantiation(SyntaxList<AttributeInstanceSyntax>::empty_list()));
    return make<BindDirectiveSyntax>(attributes, bind, target, target_instances, inst);
}

SpecifyBlockSyntax* Parser::parse_specify_block(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto specify = base_.expect(TokenKind::SpecifyKeyword);
    std::vector<MemberSyntax*> items;
    auto empty_attrs = SyntaxList<AttributeInstanceSyntax>::empty_list();
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndSpecifyKeyword) {
        auto before = base_.peek().location;
        switch (base_.peek_kind()) {
            case TokenKind::SpecParamKeyword:
                items.push_back(parse_specparam_declaration(empty_attrs));
                break;
            case TokenKind::PulseStyleOnEventKeyword:
            case TokenKind::PulseStyleOnDetectKeyword:
            case TokenKind::ShowCancelledKeyword:
            case TokenKind::NoShowCancelledKeyword: {
                auto kw = base_.consume();
                std::vector<SyntaxElement<NameSyntax>> inputs;
                while (!base_.is_at_end() && base_.peek_kind() != TokenKind::Semicolon) {
                    inputs.emplace_back(parse_name());
                    if (auto comma = base_.consume_if(TokenKind::Comma)) inputs.emplace_back(*comma);
                    else break;
                }
                auto semi = base_.expect(TokenKind::Semicolon);
                items.push_back(make<PulseStyleDeclarationSyntax>(empty_attrs, kw, make_sep_list(inputs), semi));
                break;
            }
            case TokenKind::IfKeyword: {
                auto if_kw = base_.consume();
                auto op = base_.expect(TokenKind::OpenParenthesis);
                auto* pred = parse_expression();
                auto cp = base_.expect(TokenKind::CloseParenthesis);
                auto* path = parse_path_declaration();
                items.push_back(make<ConditionalPathDeclarationSyntax>(empty_attrs, if_kw, op, pred, cp, path));
                break;
            }
            case TokenKind::IfNoneKeyword: {
                auto kw = base_.consume();
                auto* path = parse_path_declaration();
                items.push_back(make<IfNonePathDeclarationSyntax>(empty_attrs, kw, path));
                break;
            }
            case TokenKind::SystemIdentifier: {
                auto name = base_.consume();
                auto op = base_.expect(TokenKind::OpenParenthesis);
                std::vector<SyntaxElement<TimingCheckArgSyntax>> args;
                while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
                    if (base_.peek_kind() == TokenKind::Comma) {
                        args.emplace_back(make<EmptyTimingCheckArgSyntax>(Token::empty()));
                        args.emplace_back(base_.consume());
                        continue;
                    }
                    auto ak = base_.peek_kind();
                    if (ak == TokenKind::PosEdgeKeyword || ak == TokenKind::NegEdgeKeyword || ak == TokenKind::EdgeKeyword) {
                        auto edge = base_.consume();
                        EdgeControlSpecifierSyntax* edge_spec = nullptr;
                        if (ak == TokenKind::EdgeKeyword && base_.peek_kind() == TokenKind::OpenBracket) {
                            auto ob = base_.consume();
                            std::vector<SyntaxElement<EdgeDescriptorSyntax>> descs;
                            while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseBracket) {
                                auto t1 = base_.consume();
                                Token t2 = (base_.peek_kind() != TokenKind::Comma &&
                                            base_.peek_kind() != TokenKind::CloseBracket &&
                                            !base_.is_at_end())
                                    ? base_.consume() : Token::empty();
                                descs.emplace_back(make<EdgeDescriptorSyntax>(t1, t2));
                                if (auto c = base_.consume_if(TokenKind::Comma)) descs.emplace_back(*c);
                                else break;
                            }
                            auto cb = base_.expect(TokenKind::CloseBracket);
                            edge_spec = make<EdgeControlSpecifierSyntax>(ob, make_sep_list(descs), cb);
                        }
                        ExprOptions tc_opts;
                        tc_opts.disallow_triple_and = true;
                        auto* terminal = parse_sub_expression(tc_opts, 0);
                        TimingCheckEventConditionSyntax* cond = nullptr;
                        if (base_.peek_kind() == TokenKind::TripleAnd) {
                            auto op_and = base_.consume();
                            auto* c_expr = parse_expression();
                            cond = make<TimingCheckEventConditionSyntax>(op_and, c_expr);
                        }
                        args.emplace_back(make<TimingCheckEventArgSyntax>(edge, edge_spec, terminal, cond));
                    } else {
                        ExprOptions tc_opts;
                        tc_opts.allow_min_typ_max = true;
                        tc_opts.disallow_triple_and = true;
                        auto* expr = parse_sub_expression(tc_opts, 0);
                        if (base_.peek_kind() == TokenKind::TripleAnd) {
                            auto op_and = base_.consume();
                            auto* c_expr = parse_expression();
                            auto* cond = make<TimingCheckEventConditionSyntax>(op_and, c_expr);
                            args.emplace_back(make<TimingCheckEventArgSyntax>(Token::empty(), nullptr, expr, cond));
                        } else {
                            args.emplace_back(make<ExpressionTimingCheckArgSyntax>(expr));
                        }
                    }
                    if (auto comma = base_.consume_if(TokenKind::Comma)) args.emplace_back(*comma);
                    else break;
                }
                auto cp = base_.expect(TokenKind::CloseParenthesis);
                auto semi = base_.expect(TokenKind::Semicolon);
                items.push_back(make<SystemTimingCheckSyntax>(
                    empty_attrs, name, op, make_sep_list(args), cp, semi));
                break;
            }
            case TokenKind::OpenParenthesis:
                items.push_back(parse_path_declaration());
                break;
            default:
                base_.skip_token();
                break;
        }
        if (base_.peek().location == before)
            base_.skip_token();
    }
    auto end_spec = base_.expect(TokenKind::EndSpecifyKeyword);
    return make<SpecifyBlockSyntax>(attributes, specify, make_list(items), end_spec);
}

PathDeclarationSyntax* Parser::parse_path_declaration() {
    auto op = base_.expect(TokenKind::OpenParenthesis);
    auto ek = base_.peek_kind();
    Token edge_id = (ek == TokenKind::PosEdgeKeyword || ek == TokenKind::NegEdgeKeyword || ek == TokenKind::EdgeKeyword)
        ? base_.consume()
        : Token::empty();
    std::vector<SyntaxElement<NameSyntax>> inputs;
    while (true) {
        inputs.emplace_back(parse_name());
        if (auto comma = base_.consume_if(TokenKind::Comma)) inputs.emplace_back(*comma);
        else break;
    }
    Token polarity = (base_.peek_kind() == TokenKind::Plus || base_.peek_kind() == TokenKind::Minus)
        ? base_.consume()
        : Token::empty();
    Token path_op = (base_.peek_kind() == TokenKind::EqualsArrow || base_.peek_kind() == TokenKind::StarArrow)
        ? base_.consume()
        : base_.expect(TokenKind::EqualsArrow);

    PathSuffixSyntax* suffix = nullptr;
    if (base_.peek_kind() == TokenKind::OpenParenthesis) {
        // IEEE 1800 §30.4.3 edge-sensitive path suffix: `(output_list [+|-] : data_source_expr)`
        auto sop = base_.consume();
        std::vector<SyntaxElement<NameSyntax>> outputs;
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis &&
               base_.peek_kind() != TokenKind::Colon && base_.peek_kind() != TokenKind::PlusColon &&
               base_.peek_kind() != TokenKind::MinusColon && base_.peek_kind() != TokenKind::Plus &&
               base_.peek_kind() != TokenKind::Minus) {
            outputs.emplace_back(parse_name());
            if (auto comma = base_.consume_if(TokenKind::Comma)) outputs.emplace_back(*comma);
            else break;
        }
        Token s_pol = Token::empty();
        Token s_col = Token::empty();
        if (base_.peek_kind() == TokenKind::PlusColon || base_.peek_kind() == TokenKind::MinusColon) {
            s_col = base_.consume();
        } else {
            if (base_.peek_kind() == TokenKind::Plus || base_.peek_kind() == TokenKind::Minus)
                s_pol = base_.consume();
            s_col = base_.expect(TokenKind::Colon);
        }
        auto* data_expr = parse_expression();
        auto scp = base_.expect(TokenKind::CloseParenthesis);
        suffix = make<EdgeSensitivePathSuffixSyntax>(sop, make_sep_list(outputs), s_pol, s_col, data_expr, scp);
    } else {
        std::vector<SyntaxElement<NameSyntax>> outputs;
        while (true) {
            outputs.emplace_back(parse_name());
            if (auto comma = base_.consume_if(TokenKind::Comma)) outputs.emplace_back(*comma);
            else break;
        }
        suffix = make<SimplePathSuffixSyntax>(make_sep_list(outputs));
    }
    auto cp = base_.expect(TokenKind::CloseParenthesis);
    auto* desc = make<PathDescriptionSyntax>(op, edge_id, make_sep_list(inputs), polarity, path_op, suffix, cp);

    auto eq = base_.expect(TokenKind::Equals);
    Token d_open = Token::empty();
    Token d_close = Token::empty();
    std::vector<SyntaxElement<ExpressionSyntax>> delays;
    if (base_.peek_kind() == TokenKind::OpenParenthesis) {
        d_open = base_.consume();
        while (true) {
            delays.emplace_back(parse_min_typ_max_expression());
            if (auto comma = base_.consume_if(TokenKind::Comma)) delays.emplace_back(*comma);
            else break;
        }
        d_close = base_.expect(TokenKind::CloseParenthesis);
    } else {
        while (true) {
            delays.emplace_back(parse_min_typ_max_expression());
            if (auto comma = base_.consume_if(TokenKind::Comma)) delays.emplace_back(*comma);
            else break;
        }
    }
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<PathDeclarationSyntax>(
        SyntaxList<AttributeInstanceSyntax>::empty_list(), desc, eq, d_open, make_sep_list(delays), d_close, semi);
}

UdpPortListSyntax* Parser::parse_udp_port_list() {
    auto op = base_.expect(TokenKind::OpenParenthesis);
    if (base_.peek_kind() == TokenKind::Dot &&
        base_.peek_kind_at(1) == TokenKind::Star &&
        base_.peek_kind_at(2) == TokenKind::CloseParenthesis) {
        auto dot = base_.consume();
        auto star = base_.consume();
        auto cp = base_.consume();
        auto semi = base_.expect(TokenKind::Semicolon);
        return make<WildcardUdpPortListSyntax>(op, dot, star, cp, semi);
    }

    // Detect ANSI UDP port list: optional `(* ... *)` attributes followed by `output`/`input`/`reg`
    size_t idx = 0;
    while (base_.peek_kind_at(idx) == TokenKind::OpenParenthesis && base_.peek_kind_at(idx + 1) == TokenKind::Star) {
        auto after = scan_balanced_parens(idx);
        if (!after) break;
        idx = *after;
    }
    auto first_k = base_.peek_kind_at(idx);
    if (first_k == TokenKind::OutputKeyword || first_k == TokenKind::InputKeyword || first_k == TokenKind::RegKeyword) {
        std::vector<SyntaxElement<UdpPortDeclSyntax>> ports;
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
            auto pattrs = parse_attributes();
            auto pk = base_.peek_kind();
            if (pk == TokenKind::OutputKeyword || pk == TokenKind::RegKeyword) {
                auto kw = base_.consume();
                auto reg = (kw.kind == TokenKind::OutputKeyword) ? base_.consume_if_or_empty(TokenKind::RegKeyword) : Token::empty();
                auto pname = base_.expect(TokenKind::Identifier);
                EqualsValueClauseSyntax* init = base_.peek_kind() == TokenKind::Equals ? parse_equals_value_clause() : nullptr;
                ports.emplace_back(make<UdpOutputPortDeclSyntax>(pattrs, kw, reg, pname, init));
            } else {
                auto kw = base_.expect(TokenKind::InputKeyword);
                std::vector<SyntaxElement<IdentifierNameSyntax>> names;
                while (true) {
                    names.emplace_back(make<IdentifierNameSyntax>(base_.expect(TokenKind::Identifier)));
                    if (base_.peek_kind() == TokenKind::Comma) {
                        auto nk = base_.peek_kind_at(1);
                        if (nk == TokenKind::InputKeyword || nk == TokenKind::OutputKeyword ||
                            nk == TokenKind::RegKeyword ||
                            (nk == TokenKind::OpenParenthesis && base_.peek_kind_at(2) == TokenKind::Star)) {
                            break;
                        }
                        names.emplace_back(base_.consume());
                    } else {
                        break;
                    }
                }
                ports.emplace_back(make<UdpInputPortDeclSyntax>(pattrs, kw, make_sep_list(names)));
            }
            if (auto comma = base_.consume_if(TokenKind::Comma)) ports.emplace_back(*comma);
            else break;
        }
        auto cp = base_.expect(TokenKind::CloseParenthesis);
        auto semi = base_.expect(TokenKind::Semicolon);
        return make<AnsiUdpPortListSyntax>(op, make_sep_list(ports), cp, semi);
    }

    std::vector<SyntaxElement<IdentifierNameSyntax>> ports;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
        ports.emplace_back(make<IdentifierNameSyntax>(base_.expect(TokenKind::Identifier)));
        if (auto comma = base_.consume_if(TokenKind::Comma)) ports.emplace_back(*comma);
        else break;
    }
    auto cp = base_.expect(TokenKind::CloseParenthesis);
    auto semi_hdr = base_.expect(TokenKind::Semicolon);
    return make<NonAnsiUdpPortListSyntax>(op, make_sep_list(ports), cp, semi_hdr);
}

UdpDeclarationSyntax* Parser::parse_udp_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto primitive = base_.expect(TokenKind::PrimitiveKeyword);
    auto name = base_.expect(TokenKind::Identifier);
    auto* port_list = parse_udp_port_list();

    std::vector<SyntaxElement<UdpPortDeclSyntax>> port_decls;
    while (!base_.is_at_end()) {
        size_t idx = 0;
        while (base_.peek_kind_at(idx) == TokenKind::OpenParenthesis && base_.peek_kind_at(idx + 1) == TokenKind::Star) {
            auto after = scan_balanced_parens(idx);
            if (!after) break;
            idx = *after;
        }
        auto pk = base_.peek_kind_at(idx);
        if (pk != TokenKind::OutputKeyword && pk != TokenKind::InputKeyword && pk != TokenKind::RegKeyword)
            break;
        auto pattrs = parse_attributes();
        auto kw = base_.consume();
        if (kw.kind == TokenKind::OutputKeyword || kw.kind == TokenKind::RegKeyword) {
            auto reg = (kw.kind == TokenKind::OutputKeyword) ? base_.consume_if_or_empty(TokenKind::RegKeyword) : Token::empty();
            auto pname = base_.expect(TokenKind::Identifier);
            EqualsValueClauseSyntax* init = base_.peek_kind() == TokenKind::Equals ? parse_equals_value_clause() : nullptr;
            port_decls.emplace_back(make<UdpOutputPortDeclSyntax>(pattrs, kw, reg, pname, init));
            port_decls.emplace_back(base_.expect(TokenKind::Semicolon));
        } else {
            std::vector<SyntaxElement<IdentifierNameSyntax>> names;
            while (true) {
                names.emplace_back(make<IdentifierNameSyntax>(base_.expect(TokenKind::Identifier)));
                if (auto comma = base_.consume_if(TokenKind::Comma)) names.emplace_back(*comma);
                else break;
            }
            port_decls.emplace_back(make<UdpInputPortDeclSyntax>(pattrs, kw, make_sep_list(names)));
            port_decls.emplace_back(base_.expect(TokenKind::Semicolon));
        }
    }

    UdpInitialStmtSyntax* initial_stmt = nullptr;
    if (base_.peek_kind() == TokenKind::InitialKeyword) {
        auto init_kw = base_.consume();
        auto id = base_.expect(TokenKind::Identifier);
        auto eq = base_.expect(TokenKind::Equals);
        auto* val = parse_expression();
        auto s = base_.expect(TokenKind::Semicolon);
        initial_stmt = make<UdpInitialStmtSyntax>(init_kw, id, eq, val, s);
    }

    auto table = base_.expect(TokenKind::TableKeyword);
    std::vector<UdpEntrySyntax*> entries;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndTableKeyword) {
        std::vector<UdpFieldBaseSyntax*> inputs;
        while (!base_.is_at_end() &&
               base_.peek_kind() != TokenKind::Colon &&
               base_.peek_kind() != TokenKind::Semicolon &&
               base_.peek_kind() != TokenKind::EndTableKeyword) {
            inputs.push_back(parse_udp_field());
        }
        auto colon1 = base_.expect(TokenKind::Colon);
        UdpFieldBaseSyntax* field1 = nullptr;
        if (base_.peek_kind() != TokenKind::Colon &&
            base_.peek_kind() != TokenKind::Semicolon &&
            base_.peek_kind() != TokenKind::EndTableKeyword) {
            field1 = parse_udp_field();
        }
        UdpFieldBaseSyntax* current = nullptr;
        UdpFieldBaseSyntax* next_field = nullptr;
        Token colon2 = Token::empty();
        if (base_.peek_kind() == TokenKind::Colon) {
            colon2 = base_.consume();
            current = field1;
            next_field = parse_udp_field();
        } else {
            next_field = field1;
        }
        auto s = base_.expect(TokenKind::Semicolon);
        entries.push_back(make<UdpEntrySyntax>(make_list(inputs), colon1, current, colon2, next_field, s));
    }
    auto endtable = base_.expect(TokenKind::EndTableKeyword);
    auto* body = make<UdpBodySyntax>(make_sep_list(port_decls), initial_stmt, table, make_list(entries), endtable);
    auto end_prim = base_.expect(TokenKind::EndPrimitiveKeyword);
    auto* block_name = parse_named_block_clause();
    return make<UdpDeclarationSyntax>(attributes, primitive, name, port_list, body, end_prim, block_name);
}

UdpFieldBaseSyntax* Parser::parse_udp_field() {
    if (base_.peek_kind() == TokenKind::OpenParenthesis) {
        auto op = base_.consume();
        auto first = base_.consume();
        Token second = base_.peek_kind() != TokenKind::CloseParenthesis ? base_.consume() : Token::empty();
        auto cp = base_.expect(TokenKind::CloseParenthesis);
        return make<UdpEdgeFieldSyntax>(op, first, second, cp);
    }
    return make<UdpSimpleFieldSyntax>(base_.consume());
}

ConfigDeclarationSyntax* Parser::parse_config_declaration(SyntaxList<AttributeInstanceSyntax> attributes) {
    meta_.has_config_blocks = true;
    auto config = base_.expect(TokenKind::ConfigKeyword);
    auto name = base_.expect(TokenKind::Identifier);
    auto semi1 = base_.expect(TokenKind::Semicolon);
    std::vector<ParameterDeclarationStatementSyntax*> localparams;
    while (base_.peek_kind() == TokenKind::LocalParamKeyword)
        localparams.push_back(parse_parameter_declaration_statement(SyntaxList<AttributeInstanceSyntax>::empty_list()));
    auto design = base_.expect(TokenKind::DesignKeyword);
    std::vector<ConfigCellIdentifierSyntax*> top_cells;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::Semicolon)
        top_cells.push_back(parse_config_cell_id());
    auto semi2 = base_.expect(TokenKind::Semicolon);
    std::vector<ConfigRuleSyntax*> rules;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndConfigKeyword) {
        switch (base_.peek_kind()) {
            case TokenKind::DefaultKeyword: {
                auto def_kw = base_.consume();
                auto* liblist = parse_config_liblist();
                auto s = base_.expect(TokenKind::Semicolon);
                rules.push_back(make<DefaultConfigRuleSyntax>(def_kw, liblist, s));
                break;
            }
            case TokenKind::CellKeyword: {
                auto cell_kw = base_.consume();
                auto* cell_id = parse_config_cell_id();
                auto* clause = parse_config_rule_clause();
                auto s = base_.expect(TokenKind::Semicolon);
                rules.push_back(make<CellConfigRuleSyntax>(cell_kw, cell_id, clause, s));
                break;
            }
            case TokenKind::InstanceKeyword: {
                auto inst = base_.consume();
                auto top_mod = base_.expect(TokenKind::Identifier);
                std::vector<ConfigInstanceIdentifierSyntax*> inst_names;
                while (base_.peek_kind() == TokenKind::Dot) {
                    auto dot = base_.consume();
                    auto id = base_.expect(TokenKind::Identifier);
                    inst_names.push_back(make<ConfigInstanceIdentifierSyntax>(dot, id));
                }
                auto* clause = parse_config_rule_clause();
                auto s = base_.expect(TokenKind::Semicolon);
                rules.push_back(make<InstanceConfigRuleSyntax>(inst, top_mod, make_list(inst_names), clause, s));
                break;
            }
            default:
                base_.skip_token();
                break;
        }
    }
    auto end_config = base_.expect(TokenKind::EndConfigKeyword);
    auto* block_name = parse_named_block_clause();
    return make<ConfigDeclarationSyntax>(
        attributes, config, name, semi1, make_list(localparams),
        design, make_list(top_cells), semi2, make_list(rules), end_config, block_name);
}

ConfigCellIdentifierSyntax* Parser::parse_config_cell_id() {
    auto first = base_.expect(TokenKind::Identifier);
    if (base_.peek_kind() == TokenKind::Dot) {
        auto dot = base_.consume();
        auto second = base_.expect(TokenKind::Identifier);
        return make<ConfigCellIdentifierSyntax>(first, dot, second);
    }
    return make<ConfigCellIdentifierSyntax>(Token::empty(), Token::empty(), first);
}

ConfigLiblistSyntax* Parser::parse_config_liblist() {
    auto kw = base_.expect(TokenKind::LibListKeyword);
    std::vector<Token> libs;
    while (base_.peek_kind() == TokenKind::Identifier)
        libs.push_back(base_.consume());
    return make<ConfigLiblistSyntax>(kw, make_token_list(libs));
}

ConfigRuleClauseSyntax* Parser::parse_config_rule_clause() {
    if (base_.peek_kind() == TokenKind::UseKeyword) {
        auto use_kw = base_.consume();
        ConfigCellIdentifierSyntax* name = base_.peek_kind() == TokenKind::Identifier ? parse_config_cell_id() : nullptr;
        ParameterValueAssignmentSyntax* param_assigns = base_.peek_kind() == TokenKind::Hash ? parse_parameter_value_assignment() : nullptr;
        Token colon = Token::empty();
        Token config = Token::empty();
        if (base_.peek_kind() == TokenKind::Colon) {
            colon = base_.consume();
            config = base_.expect(TokenKind::ConfigKeyword);
        }
        return make<ConfigUseClauseSyntax>(use_kw, name, param_assigns, colon, config);
    }
    return parse_config_liblist();
}

MemberSyntax* Parser::parse_extern_member(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto ext_kw = base_.expect(TokenKind::ExternKeyword);
    auto actual_attrs = parse_attributes();
    switch (base_.peek_kind()) {
        case TokenKind::ModuleKeyword:
        case TokenKind::MacromoduleKeyword:
        case TokenKind::InterfaceKeyword:
        case TokenKind::ProgramKeyword:
            return make<ExternModuleDeclSyntax>(attributes, ext_kw, actual_attrs, parse_module_header());
        case TokenKind::PrimitiveKeyword: {
            auto prim = base_.consume();
            auto name = base_.expect(TokenKind::Identifier);
            auto* port_list = parse_udp_port_list();
            return make<ExternUdpDeclSyntax>(attributes, ext_kw, actual_attrs, prim, name, port_list);
        }
        case TokenKind::ForkJoinKeyword:
        case TokenKind::FunctionKeyword:
        case TokenKind::TaskKeyword: {
            auto fj = base_.consume_if_or_empty(TokenKind::ForkJoinKeyword);
            auto* proto = parse_function_prototype();
            auto semi = base_.expect(TokenKind::Semicolon);
            return make<ExternInterfaceMethodSyntax>(attributes, ext_kw, fj, proto, semi);
        }
        default: {
            std::vector<Token> mods{ext_kw};
            auto semi = base_.expect(TokenKind::Semicolon);
            return make<EmptyMemberSyntax>(attributes, make_token_list(mods), semi);
        }
    }
}

ElabSystemTaskSyntax* Parser::parse_elab_system_task(SyntaxList<AttributeInstanceSyntax> attributes) {
    auto name = base_.expect(TokenKind::SystemIdentifier);
    ArgumentListSyntax* args = base_.peek_kind() == TokenKind::OpenParenthesis ? parse_argument_list() : nullptr;
    auto semi = base_.expect(TokenKind::Semicolon);
    return make<ElabSystemTaskSyntax>(attributes, name, args, semi);
}

} // namespace vfe::parsing
