#include "vfe/parsing/parser.hpp"

#include "vfe/syntax/syntax_facts.hpp"

namespace vfe::parsing {

using namespace syntax;
using namespace diagnostics;

StatementSyntax* Parser::parse_statement() {
    if (!base_.enter_recursion()) {
        return make<EmptyStatementSyntax>(
            nullptr,
            SyntaxList<AttributeInstanceSyntax>::empty_list(),
            Token::create_missing(TokenKind::Semicolon, base_.peek().location));
    }

    auto* label = parse_named_label();
    auto attributes = parse_attributes();
    auto* stmt = parse_statement_inner(label, attributes);
    base_.leave_recursion();
    return stmt;
}

StatementSyntax* Parser::parse_statement_inner(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    auto pk = base_.peek_kind();
    Token unique_or_priority = (pk == TokenKind::UniqueKeyword || pk == TokenKind::Unique0Keyword ||
                                pk == TokenKind::PriorityKeyword)
        ? base_.consume() : Token::empty();

    switch (base_.peek_kind()) {
        case TokenKind::Semicolon:
            return make<EmptyStatementSyntax>(label, attributes, base_.consume());
        case TokenKind::BeginKeyword:
            return parse_block_statement(label, attributes, true);
        case TokenKind::ForkKeyword:
            return parse_block_statement(label, attributes, false);
        case TokenKind::IfKeyword:
            return parse_conditional_statement(label, attributes, unique_or_priority);
        case TokenKind::CaseKeyword:
        case TokenKind::CaseXKeyword:
        case TokenKind::CaseZKeyword:
            return parse_case_statement(label, attributes, unique_or_priority);
        case TokenKind::ForKeyword:
            return parse_for_statement(label, attributes);
        case TokenKind::ForeachKeyword:
            return parse_foreach_statement(label, attributes);
        case TokenKind::WhileKeyword:
        case TokenKind::RepeatKeyword:
            return parse_loop_statement(label, attributes);
        case TokenKind::DoKeyword:
            return parse_do_while_statement(label, attributes);
        case TokenKind::ForeverKeyword: {
            Token kw = base_.consume();
            return make<ForeverStatementSyntax>(label, attributes, kw, parse_statement());
        }
        case TokenKind::ReturnKeyword:
            return parse_return_statement(label, attributes);
        case TokenKind::BreakKeyword:
        case TokenKind::ContinueKeyword: {
            Token kw = base_.consume();
            return make<JumpStatementSyntax>(label, attributes, kw, base_.expect(TokenKind::Semicolon));
        }
        case TokenKind::DisableKeyword:
            return parse_disable_statement(label, attributes);
        case TokenKind::WaitKeyword:
            return parse_wait_statement(label, attributes);
        case TokenKind::WaitOrderKeyword:
            return parse_wait_order_statement(label, attributes);
        case TokenKind::AssignKeyword:
        case TokenKind::ForceKeyword:
            return parse_procedural_assign_statement(label, attributes);
        case TokenKind::DeassignKeyword:
        case TokenKind::ReleaseKeyword:
            return parse_procedural_deassign_statement(label, attributes);
        case TokenKind::MinusArrow:
        case TokenKind::MinusDoubleArrow:
            return parse_event_trigger_statement(label, attributes);
        case TokenKind::Hash:
        case TokenKind::DoubleHash:
        case TokenKind::At: {
            auto* tc = parse_timing_control();
            return make<TimingControlStatementSyntax>(label, attributes, tc, parse_statement());
        }
        case TokenKind::VoidKeyword:
            if (base_.peek_kind_at(1) == TokenKind::Apostrophe) {
                Token vkw = base_.consume();
                Token ap = base_.consume();
                Token op = base_.expect(TokenKind::OpenParenthesis);
                auto* e = parse_expression_or_assignment();
                Token cp = base_.expect(TokenKind::CloseParenthesis);
                Token semi = base_.expect(TokenKind::Semicolon);
                return make<VoidCastedCallStatementSyntax>(label, attributes, vkw, ap, op, e, cp, semi);
            }
            break;
        case TokenKind::AssertKeyword:
        case TokenKind::AssumeKeyword:
        case TokenKind::CoverKeyword:
        case TokenKind::RestrictKeyword:
        case TokenKind::ExpectKeyword:
            return parse_assertion_statement(label, attributes);
        case TokenKind::RandCaseKeyword:
            return parse_rand_case_statement(label, attributes);
        case TokenKind::RandSequenceKeyword:
            return parse_rand_sequence_statement(label, attributes);
        default:
            break;
    }

    if (is_hierarchy_instantiation(0) || is_scoped_checker_instantiation(0)) {
        auto* ci = parse_checker_instantiation(SyntaxList<AttributeInstanceSyntax>::empty_list());
        return make<CheckerInstanceStatementSyntax>(label, attributes, ci);
    }

    auto* expr = parse_expression_or_assignment();
    return make<ExpressionStatementSyntax>(label, attributes, expr, base_.expect(TokenKind::Semicolon));
}

ReturnStatementSyntax* Parser::parse_return_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token kw = base_.consume();
    ExpressionSyntax* val = base_.peek_kind() == TokenKind::Semicolon ? nullptr : parse_expression();
    return make<ReturnStatementSyntax>(label, attributes, kw, val, base_.expect(TokenKind::Semicolon));
}

ProceduralAssignStatementSyntax* Parser::parse_procedural_assign_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token kw = base_.consume();
    auto kind = kw.kind == TokenKind::AssignKeyword
        ? SyntaxKind::ProceduralAssignStatement : SyntaxKind::ProceduralForceStatement;
    auto* e = parse_expression_or_assignment();
    return make<ProceduralAssignStatementSyntax>(kind, label, attributes, kw, e, base_.expect(TokenKind::Semicolon));
}

ProceduralDeassignStatementSyntax* Parser::parse_procedural_deassign_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token kw = base_.consume();
    auto kind = kw.kind == TokenKind::DeassignKeyword
        ? SyntaxKind::ProceduralDeassignStatement : SyntaxKind::ProceduralReleaseStatement;
    auto* e = parse_expression();
    return make<ProceduralDeassignStatementSyntax>(kind, label, attributes, kw, e, base_.expect(TokenKind::Semicolon));
}

EventTriggerStatementSyntax* Parser::parse_event_trigger_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token trigger = base_.consume();
    auto kind = trigger.kind == TokenKind::MinusArrow
        ? SyntaxKind::BlockingEventTriggerStatement : SyntaxKind::NonblockingEventTriggerStatement;
    TimingControlSyntax* timing = (kind == SyntaxKind::NonblockingEventTriggerStatement &&
                                   SyntaxFacts::is_possible_delay_or_event_control(base_.peek_kind()))
        ? parse_timing_control() : nullptr;
    auto* name = parse_name();
    return make<EventTriggerStatementSyntax>(kind, label, attributes, trigger, timing, name,
                                             base_.expect(TokenKind::Semicolon));
}

SyntaxList<SyntaxNode> Parser::parse_block_items(bool (*is_end)(TokenKind)) {
    std::vector<SyntaxNode*> items;
    while (!base_.is_at_end() && !is_end(base_.peek_kind()))
        items.push_back(parse_block_item());
    return make_list(items);
}

SyntaxNode* Parser::parse_block_item() {
    auto k = base_.peek_kind();
    auto empty_attrs = SyntaxList<AttributeInstanceSyntax>::empty_list();
    switch (k) {
        case TokenKind::ParameterKeyword:
        case TokenKind::LocalParamKeyword:
            return parse_parameter_declaration_statement(empty_attrs);
        case TokenKind::TypedefKeyword:
            return parse_typedef_declaration(empty_attrs);
        case TokenKind::NetTypeKeyword:
            return parse_net_type_declaration(empty_attrs);
        case TokenKind::ImportKeyword:
            return parse_package_import_declaration(empty_attrs);
        case TokenKind::LetKeyword:
            return parse_let_declaration(empty_attrs);
        case TokenKind::ConstKeyword:
            if (base_.peek_kind_at(1) == TokenKind::RefKeyword)
                return parse_port_declaration(empty_attrs);
            break;
        default:
            break;
    }

    if (is_variable_declaration())
        return parse_data_declaration(empty_attrs);

    if (k == TokenKind::OpenParenthesis && base_.peek_kind_at(1) == TokenKind::Star) {
        auto attrs = parse_attributes();
        return is_variable_declaration()
            ? static_cast<SyntaxNode*>(parse_data_declaration(attrs))
            : static_cast<SyntaxNode*>(parse_statement_inner(nullptr, attrs));
    }

    if (!SyntaxFacts::is_possible_statement(k)) {
        auto loc = base_.peek().location;
        base_.add_diag(DiagCode::ExpectedStatement, loc);
        base_.skip_token();
        return make<EmptyStatementSyntax>(nullptr, empty_attrs, Token::create_missing(TokenKind::Semicolon, loc));
    }

    return parse_statement();
}

BlockStatementSyntax* Parser::parse_block_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes, bool is_sequential) {
    Token begin = base_.consume();
    auto* block_name = parse_named_block_clause();
    auto items = is_sequential
        ? parse_block_items([](TokenKind k) { return k == TokenKind::EndKeyword; })
        : parse_block_items([](TokenKind k) {
              return k == TokenKind::JoinKeyword || k == TokenKind::JoinAnyKeyword || k == TokenKind::JoinNoneKeyword;
          });
    Token end;
    if (is_sequential) {
        end = base_.expect(TokenKind::EndKeyword);
    } else {
        auto pk = base_.peek_kind();
        end = (pk == TokenKind::JoinKeyword || pk == TokenKind::JoinAnyKeyword || pk == TokenKind::JoinNoneKeyword)
            ? base_.consume() : base_.expect(TokenKind::JoinKeyword);
    }
    auto* end_block_name = parse_named_block_clause();
    return make<BlockStatementSyntax>(
        is_sequential ? SyntaxKind::SequentialBlockStatement : SyntaxKind::ParallelBlockStatement,
        label, attributes, begin, block_name, items, end, end_block_name);
}

ConditionalStatementSyntax* Parser::parse_conditional_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes,
    const Token& unique_or_priority) {
    Token if_kw = base_.expect(TokenKind::IfKeyword);
    Token op = base_.expect(TokenKind::OpenParenthesis);
    auto* predicate = parse_conditional_predicate();
    Token cp = base_.expect(TokenKind::CloseParenthesis);
    auto* stmt = parse_statement();
    ElseClauseSyntax* else_clause = nullptr;
    if (base_.peek_kind() == TokenKind::ElseKeyword) {
        Token ek = base_.consume();
        else_clause = make<ElseClauseSyntax>(ek, parse_statement());
    }
    return make<ConditionalStatementSyntax>(label, attributes, unique_or_priority, if_kw, op,
                                            predicate, cp, stmt, else_clause);
}

CaseStatementSyntax* Parser::parse_case_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes,
    const Token& unique_or_priority) {
    Token case_kw = base_.consume();
    Token op = base_.expect(TokenKind::OpenParenthesis);
    auto* expr = parse_expression();
    Token cp = base_.expect(TokenKind::CloseParenthesis);
    Token matches_or_inside = (base_.peek_kind() == TokenKind::MatchesKeyword ||
                               base_.peek_kind() == TokenKind::InsideKeyword)
        ? base_.consume() : Token::empty();
    bool is_matches = matches_or_inside.kind == TokenKind::MatchesKeyword;
    bool is_inside = matches_or_inside.kind == TokenKind::InsideKeyword;

    std::vector<CaseItemSyntax*> items;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndCaseKeyword) {
        uint64_t before = base_.consumed_count();
        if (base_.peek_kind() == TokenKind::DefaultKeyword) {
            Token def_kw = base_.consume();
            Token colon = base_.consume_if_or_empty(TokenKind::Colon);
            items.push_back(make<DefaultCaseItemSyntax>(def_kw, colon, parse_statement()));
        } else if (is_matches) {
            auto* pattern = parse_pattern();
            Token triple_and = Token::empty();
            ExpressionSyntax* guard = nullptr;
            if (base_.peek_kind() == TokenKind::TripleAnd) {
                triple_and = base_.consume();
                guard = parse_expression();
            }
            Token colon = base_.expect(TokenKind::Colon);
            items.push_back(make<PatternCaseItemSyntax>(pattern, triple_and, guard, colon, parse_statement()));
        } else {
            std::vector<SyntaxElement<ExpressionSyntax>> exprs;
            while (!base_.is_at_end() && base_.peek_kind() != TokenKind::Colon &&
                   base_.peek_kind() != TokenKind::EndCaseKeyword) {
                exprs.emplace_back(is_inside ? parse_value_range_element() : parse_expression());
                if (auto comma = base_.consume_if(TokenKind::Comma)) exprs.emplace_back(*comma);
                else break;
            }
            Token colon = base_.expect(TokenKind::Colon);
            items.push_back(make<StandardCaseItemSyntax>(make_sep_list(exprs), colon, parse_statement()));
        }
        if (base_.consumed_count() == before) base_.skip_token();
    }
    Token endcase = base_.expect(TokenKind::EndCaseKeyword);
    return make<CaseStatementSyntax>(label, attributes, unique_or_priority, case_kw, op, expr, cp,
                                     matches_or_inside, make_list(items), endcase);
}

ForLoopStatementSyntax* Parser::parse_for_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token for_kw = base_.expect(TokenKind::ForKeyword);
    Token op = base_.expect(TokenKind::OpenParenthesis);
    std::vector<SyntaxElement<SyntaxNode>> initializers;
    if (base_.peek_kind() != TokenKind::Semicolon) {
        bool in_var_decl = false;
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::Semicolon &&
               base_.peek_kind() != TokenKind::CloseParenthesis) {
            if (base_.peek_kind() == TokenKind::VarKeyword || is_for_var_decl()) {
                in_var_decl = true;
                Token var_kw = base_.consume_if_or_empty(TokenKind::VarKeyword);
                auto* dt = parse_data_type(false);
                auto* decl = parse_declarator();
                initializers.emplace_back(make<ForVariableDeclarationSyntax>(var_kw, dt, decl));
            } else if (in_var_decl) {
                initializers.emplace_back(make<ForVariableDeclarationSyntax>(Token::empty(), nullptr, parse_declarator()));
            } else {
                initializers.emplace_back(parse_expression_or_assignment());
            }
            if (auto comma = base_.consume_if(TokenKind::Comma)) initializers.emplace_back(*comma);
            else break;
        }
    }
    Token semi1 = base_.expect(TokenKind::Semicolon);
    ExpressionSyntax* stop_expr = base_.peek_kind() == TokenKind::Semicolon ? nullptr : parse_expression();
    Token semi2 = base_.expect(TokenKind::Semicolon);
    std::vector<SyntaxElement<ExpressionSyntax>> steps;
    if (base_.peek_kind() != TokenKind::CloseParenthesis) {
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
            steps.emplace_back(parse_expression_or_assignment());
            if (auto comma = base_.consume_if(TokenKind::Comma)) steps.emplace_back(*comma);
            else break;
        }
    }
    Token cp = base_.expect(TokenKind::CloseParenthesis);
    auto* stmt = parse_statement();
    return make<ForLoopStatementSyntax>(label, attributes, for_kw, op, make_sep_list(initializers),
                                        semi1, stop_expr, semi2, make_sep_list(steps), cp, stmt);
}

bool Parser::is_for_var_decl() {
    auto k = base_.peek_kind();
    if (SyntaxFacts::get_integer_type(k) != SyntaxKind::Unknown ||
        SyntaxFacts::get_keyword_type(k) != SyntaxKind::Unknown ||
        k == TokenKind::EnumKeyword || k == TokenKind::StructKeyword ||
        k == TokenKind::UnionKeyword) {
        return base_.peek_kind_at(1) != TokenKind::Apostrophe;
    }
    if (k == TokenKind::Identifier || k == TokenKind::UnitSystemName) {
        if (auto after = scan_qualified_name(0))
            return base_.peek_kind_at(*after) == TokenKind::Identifier;
    }
    return false;
}

ForeachLoopListSyntax* Parser::parse_foreach_loop_list() {
    Token op = base_.expect(TokenKind::OpenParenthesis);
    auto* array_name = parse_name(NameOptions::Foreach);
    Token ob = base_.expect(TokenKind::OpenBracket);
    std::vector<SyntaxElement<NameSyntax>> loop_vars;
    if (base_.peek_kind() != TokenKind::CloseBracket) {
        while (base_.peek_kind() != TokenKind::CloseBracket && !base_.is_at_end()) {
            if (base_.peek_kind() == TokenKind::Comma) {
                loop_vars.emplace_back(make<EmptyIdentifierNameSyntax>(Token::empty()));
                loop_vars.emplace_back(base_.consume());
                if (base_.peek_kind() == TokenKind::CloseBracket) {
                    loop_vars.emplace_back(make<EmptyIdentifierNameSyntax>(Token::empty()));
                    break;
                }
                continue;
            }
            loop_vars.emplace_back(make<IdentifierNameSyntax>(base_.expect(TokenKind::Identifier)));
            if (auto comma = base_.consume_if(TokenKind::Comma)) {
                loop_vars.emplace_back(*comma);
                if (base_.peek_kind() == TokenKind::CloseBracket) {
                    loop_vars.emplace_back(make<EmptyIdentifierNameSyntax>(Token::empty()));
                    break;
                }
            } else {
                break;
            }
        }
    }
    Token cb = base_.expect(TokenKind::CloseBracket);
    Token cp = base_.expect(TokenKind::CloseParenthesis);
    return make<ForeachLoopListSyntax>(op, array_name, ob, make_sep_list(loop_vars), cb, cp);
}

ForeachLoopStatementSyntax* Parser::parse_foreach_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token kw = base_.expect(TokenKind::ForeachKeyword);
    auto* list = parse_foreach_loop_list();
    return make<ForeachLoopStatementSyntax>(label, attributes, kw, list, parse_statement());
}

LoopStatementSyntax* Parser::parse_loop_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token kw = base_.consume();
    Token op = base_.expect(TokenKind::OpenParenthesis);
    auto* e = parse_expression();
    Token cp = base_.expect(TokenKind::CloseParenthesis);
    return make<LoopStatementSyntax>(label, attributes, kw, op, e, cp, parse_statement());
}

DoWhileStatementSyntax* Parser::parse_do_while_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token dkw = base_.expect(TokenKind::DoKeyword);
    auto* body = parse_statement();
    Token wkw = base_.expect(TokenKind::WhileKeyword);
    Token op = base_.expect(TokenKind::OpenParenthesis);
    auto* e = parse_expression();
    Token cp = base_.expect(TokenKind::CloseParenthesis);
    Token semi = base_.expect(TokenKind::Semicolon);
    return make<DoWhileStatementSyntax>(label, attributes, dkw, body, wkw, op, e, cp, semi);
}

StatementSyntax* Parser::parse_disable_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token dis = base_.expect(TokenKind::DisableKeyword);
    if (base_.peek_kind() == TokenKind::ForkKeyword) {
        Token fk = base_.consume();
        return make<DisableForkStatementSyntax>(label, attributes, dis, fk, base_.expect(TokenKind::Semicolon));
    }
    auto* name = parse_name();
    return make<DisableStatementSyntax>(label, attributes, dis, name, base_.expect(TokenKind::Semicolon));
}

StatementSyntax* Parser::parse_wait_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token wait = base_.expect(TokenKind::WaitKeyword);
    if (base_.peek_kind() == TokenKind::ForkKeyword) {
        Token fk = base_.consume();
        return make<WaitForkStatementSyntax>(label, attributes, wait, fk, base_.expect(TokenKind::Semicolon));
    }
    Token op = base_.expect(TokenKind::OpenParenthesis);
    auto* e = parse_expression();
    Token cp = base_.expect(TokenKind::CloseParenthesis);
    return make<WaitStatementSyntax>(label, attributes, wait, op, e, cp, parse_statement());
}

WaitOrderStatementSyntax* Parser::parse_wait_order_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token wo = base_.expect(TokenKind::WaitOrderKeyword);
    Token op = base_.expect(TokenKind::OpenParenthesis);
    std::vector<SyntaxElement<NameSyntax>> names;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
        names.emplace_back(parse_name());
        if (auto comma = base_.consume_if(TokenKind::Comma)) names.emplace_back(*comma);
        else break;
    }
    Token cp = base_.expect(TokenKind::CloseParenthesis);
    return make<WaitOrderStatementSyntax>(label, attributes, wo, op, make_sep_list(names), cp, parse_action_block());
}

ActionBlockSyntax* Parser::parse_action_block() {
    if (base_.peek_kind() == TokenKind::ElseKeyword) {
        Token ek = base_.consume();
        return make<ActionBlockSyntax>(nullptr, make<ElseClauseSyntax>(ek, parse_statement()));
    }
    auto* stmt = parse_statement();
    ElseClauseSyntax* else_clause = nullptr;
    if (stmt->kind != SyntaxKind::EmptyStatement && base_.peek_kind() == TokenKind::ElseKeyword) {
        Token ek = base_.consume();
        else_clause = make<ElseClauseSyntax>(ek, parse_statement());
    }
    return make<ActionBlockSyntax>(stmt, else_clause);
}

StatementSyntax* Parser::parse_assertion_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token keyword = base_.consume();
    auto next = base_.peek_kind();

    if (next == TokenKind::PropertyKeyword || next == TokenKind::SequenceKeyword ||
        keyword.kind == TokenKind::ExpectKeyword) {
        Token prop_or_seq = (next == TokenKind::PropertyKeyword || next == TokenKind::SequenceKeyword)
            ? base_.consume() : Token::empty();
        SyntaxKind kind = SyntaxKind::ExpectPropertyStatement;
        if (keyword.kind == TokenKind::AssertKeyword) kind = SyntaxKind::AssertPropertyStatement;
        else if (keyword.kind == TokenKind::AssumeKeyword) kind = SyntaxKind::AssumePropertyStatement;
        else if (keyword.kind == TokenKind::CoverKeyword)
            kind = (prop_or_seq.kind == TokenKind::SequenceKeyword)
                ? SyntaxKind::CoverSequenceStatement : SyntaxKind::CoverPropertyStatement;
        else if (keyword.kind == TokenKind::RestrictKeyword) kind = SyntaxKind::RestrictPropertyStatement;

        Token op = base_.expect(TokenKind::OpenParenthesis);
        auto* spec = parse_property_spec();
        Token cp = base_.expect(TokenKind::CloseParenthesis);
        return make<ConcurrentAssertionStatementSyntax>(kind, label, attributes, keyword, prop_or_seq,
                                                        op, spec, cp, parse_action_block());
    }

    DeferredAssertionSyntax* delay = nullptr;
    if (next == TokenKind::Hash) {
        Token h = base_.consume();
        delay = make<DeferredAssertionSyntax>(h, base_.expect(TokenKind::IntegerLiteral), Token::empty());
    } else if (next == TokenKind::FinalKeyword) {
        delay = make<DeferredAssertionSyntax>(Token::empty(), Token::empty(), base_.consume());
    }

    SyntaxKind imm_kind = SyntaxKind::ImmediateCoverStatement;
    if (keyword.kind == TokenKind::AssertKeyword) imm_kind = SyntaxKind::ImmediateAssertStatement;
    else if (keyword.kind == TokenKind::AssumeKeyword) imm_kind = SyntaxKind::ImmediateAssumeStatement;

    auto* expr = parse_parenthesized_expression();
    return make<ImmediateAssertionStatementSyntax>(imm_kind, label, attributes, keyword, delay, expr, parse_action_block());
}

RandCaseStatementSyntax* Parser::parse_rand_case_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token kw = base_.expect(TokenKind::RandCaseKeyword);
    std::vector<RandCaseItemSyntax*> items;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndCaseKeyword) {
        uint64_t before = base_.consumed_count();
        auto* e = parse_expression();
        Token col = base_.expect(TokenKind::Colon);
        items.push_back(make<RandCaseItemSyntax>(e, col, parse_statement()));
        if (base_.consumed_count() == before) base_.skip_token();
    }
    return make<RandCaseStatementSyntax>(label, attributes, kw, make_list(items),
                                         base_.expect(TokenKind::EndCaseKeyword));
}

RandSequenceStatementSyntax* Parser::parse_rand_sequence_statement(
    NamedLabelSyntax* label, SyntaxList<AttributeInstanceSyntax> attributes) {
    Token kw = base_.expect(TokenKind::RandSequenceKeyword);
    Token op = base_.expect(TokenKind::OpenParenthesis);
    Token first_prod = base_.consume_if_or_empty(TokenKind::Identifier);
    Token cp = base_.expect(TokenKind::CloseParenthesis);
    std::vector<ProductionSyntax*> productions;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndSequenceKeyword) {
        auto prod_before = base_.peek().location;
        DataTypeSyntax* dt = (base_.peek_kind() != TokenKind::Identifier ||
                              base_.peek_kind_at(1) == TokenKind::Identifier)
            ? parse_data_type(false) : nullptr;
        Token name = base_.expect(TokenKind::Identifier);
        FunctionPortListSyntax* port_list = base_.peek_kind() == TokenKind::OpenParenthesis
            ? parse_function_port_list() : nullptr;
        Token colon = base_.expect(TokenKind::Colon);
        std::vector<SyntaxElement<RsRuleSyntax>> rules;
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::Semicolon &&
               base_.peek_kind() != TokenKind::EndSequenceKeyword) {
            RandJoinClauseSyntax* rand_join = nullptr;
            if (base_.peek_kind() == TokenKind::RandKeyword && base_.peek_kind_at(1) == TokenKind::JoinKeyword) {
                Token rkw = base_.consume();
                Token jkw = base_.consume();
                ParenthesizedExpressionSyntax* jexpr = nullptr;
                if (base_.peek_kind() == TokenKind::OpenParenthesis) {
                    Token jop = base_.consume();
                    auto* inner = parse_expression();
                    Token jcp = base_.expect(TokenKind::CloseParenthesis);
                    jexpr = make<ParenthesizedExpressionSyntax>(jop, inner, jcp);
                }
                rand_join = make<RandJoinClauseSyntax>(rkw, jkw, jexpr);
            }
            std::vector<RsProdSyntax*> prods;
            while (!base_.is_at_end() && base_.peek_kind() != TokenKind::Or &&
                   base_.peek_kind() != TokenKind::Semicolon &&
                   base_.peek_kind() != TokenKind::ColonEquals &&
                   base_.peek_kind() != TokenKind::EndSequenceKeyword) {
                auto before = base_.peek().location;
                prods.push_back(parse_rs_prod());
                if (base_.peek().location == before) {
                    base_.skip_token();
                    break;
                }
            }
            RsWeightClauseSyntax* weight_clause = nullptr;
            if (base_.peek_kind() == TokenKind::ColonEquals) {
                Token ce = base_.consume();
                auto* weight = parse_rs_weight();
                RsProdSyntax* code_block = base_.peek_kind() == TokenKind::OpenBrace ? parse_rs_code_block() : nullptr;
                weight_clause = make<RsWeightClauseSyntax>(ce, weight, code_block);
            }
            rules.emplace_back(make<RsRuleSyntax>(rand_join, make_list(prods), weight_clause));
            if (auto bar = base_.consume_if(TokenKind::Or)) rules.emplace_back(*bar);
            else break;
        }
        Token semi = base_.expect(TokenKind::Semicolon);
        productions.push_back(make<ProductionSyntax>(dt, name, port_list, colon, make_sep_list(rules), semi));
        if (base_.peek().location == prod_before) base_.skip_token();
    }
    return make<RandSequenceStatementSyntax>(label, attributes, kw, op, first_prod, cp,
                                             make_list(productions), base_.expect(TokenKind::EndSequenceKeyword));
}

RsProdItemSyntax* Parser::parse_rs_prod_item() {
    Token name = base_.expect(TokenKind::Identifier);
    ArgumentListSyntax* args = base_.peek_kind() == TokenKind::OpenParenthesis ? parse_argument_list() : nullptr;
    return make<RsProdItemSyntax>(name, args);
}

ExpressionSyntax* Parser::parse_rs_weight() {
    // IEEE 1800 §A.6.12: rs_weight_specification ::= integral_number | ps_identifier | ( expression )
    // Must NOT consume `|` (bitwise OR), which separates rs_rules!
    return parse_sub_expression({}, 8);
}

RsProdSyntax* Parser::parse_rs_prod() {
    switch (base_.peek_kind()) {
        case TokenKind::OpenBrace:
            return parse_rs_code_block();
        case TokenKind::IfKeyword: {
            Token ikw = base_.consume();
            Token op = base_.expect(TokenKind::OpenParenthesis);
            auto* cond = parse_expression();
            Token cp = base_.expect(TokenKind::CloseParenthesis);
            auto* if_item = parse_rs_prod_item();
            RsElseClauseSyntax* els = nullptr;
            if (base_.peek_kind() == TokenKind::ElseKeyword) {
                Token ekw = base_.consume();
                els = make<RsElseClauseSyntax>(ekw, parse_rs_prod_item());
            }
            return make<RsIfElseSyntax>(ikw, op, cond, cp, if_item, els);
        }
        case TokenKind::RepeatKeyword: {
            Token rkw = base_.consume();
            Token op = base_.expect(TokenKind::OpenParenthesis);
            auto* expr = parse_expression();
            Token cp = base_.expect(TokenKind::CloseParenthesis);
            return make<RsRepeatSyntax>(rkw, op, expr, cp, parse_rs_prod_item());
        }
        case TokenKind::CaseKeyword: {
            Token ckw = base_.consume();
            Token op = base_.expect(TokenKind::OpenParenthesis);
            auto* expr = parse_expression();
            Token cp = base_.expect(TokenKind::CloseParenthesis);
            std::vector<RsCaseItemSyntax*> items;
            while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndCaseKeyword) {
                auto before = base_.peek().location;
                if (base_.peek_kind() == TokenKind::DefaultKeyword) {
                    Token dkw = base_.consume();
                    Token col = base_.consume_if_or_empty(TokenKind::Colon);
                    auto* item = parse_rs_prod_item();
                    Token semi = base_.expect(TokenKind::Semicolon);
                    items.push_back(make<DefaultRsCaseItemSyntax>(dkw, col, item, semi));
                } else {
                    auto exprs = parse_expression_list(TokenKind::Colon);
                    Token col = base_.expect(TokenKind::Colon);
                    auto* item = parse_rs_prod_item();
                    Token semi = base_.expect(TokenKind::Semicolon);
                    items.push_back(make<StandardRsCaseItemSyntax>(exprs, col, item, semi));
                }
                if (base_.peek().location == before) base_.skip_token();
            }
            Token endcase = base_.expect(TokenKind::EndCaseKeyword);
            return make<RsCaseSyntax>(ckw, op, expr, cp, make_list(items), endcase);
        }
        default:
            return parse_rs_prod_item();
    }
}

RsCodeBlockSyntax* Parser::parse_rs_code_block() {
    Token ob = base_.expect(TokenKind::OpenBrace);
    auto items = parse_block_items([](TokenKind k) { return k == TokenKind::CloseBrace; });
    return make<RsCodeBlockSyntax>(ob, items, base_.expect(TokenKind::CloseBrace));
}

ExpressionSyntax* Parser::parse_expression_no_lte() {
    ExprOptions opts;
    opts.disallow_less_than_equals = true;
    return parse_sub_expression(opts, 0);
}

} // namespace vfe::parsing
