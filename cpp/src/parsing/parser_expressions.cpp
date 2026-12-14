#include "vfe/parsing/parser.hpp"

#include "vfe/parsing/number_parser.hpp"
#include "vfe/syntax/syntax_facts.hpp"

namespace vfe::parsing {

using namespace syntax;
using namespace diagnostics;

ExpressionSyntax* Parser::parse_expression() {
    return parse_sub_expression({}, 0);
}

ExpressionSyntax* Parser::parse_expression_or_assignment() {
    ExprOptions opts;
    opts.allow_assignment = true;
    return parse_sub_expression(opts, 0);
}

ExpressionSyntax* Parser::parse_min_typ_max_expression() {
    ExprOptions opts;
    opts.allow_min_typ_max = true;
    return parse_sub_expression(opts, 0);
}

ExpressionSyntax* Parser::parse_sub_expression(ExprOptions opts, int min_prec) {
    if (!base_.enter_recursion()) {
        return make<LiteralExpressionSyntax>(
            SyntaxKind::IntegerLiteralExpression,
            Token::create_missing(TokenKind::IntegerLiteral, base_.peek().location));
    }

    ExpressionSyntax* left = parse_prefix_expression(opts);

    while (true) {
        auto kind = base_.peek_kind();

        if (opts.allow_min_typ_max && min_prec == 0 && kind == TokenKind::Colon) {
            Token c1 = base_.consume();
            ExprOptions inner = opts;
            inner.allow_min_typ_max = false;
            auto* typ = parse_sub_expression(inner, 0);
            Token c2 = base_.expect(TokenKind::Colon);
            auto* max = parse_sub_expression(inner, 0);
            left = make<MinTypMaxExpressionSyntax>(left, c1, typ, c2, max);
            break;
        }

        if (min_prec <= 3 && (kind == TokenKind::Question || kind == TokenKind::MatchesKeyword ||
                              (!opts.disallow_triple_and && kind == TokenKind::TripleAnd))) {
            auto* cond_pred = parse_conditional_predicate_rest(left);
            if (base_.peek_kind() == TokenKind::Question) {
                Token q = base_.consume();
                auto attrs = parse_attributes();
                ExprOptions true_opts = opts;
                true_opts.allow_min_typ_max = false;
                auto* true_expr = parse_sub_expression(true_opts, 0);
                Token colon = base_.expect(TokenKind::Colon);
                auto* false_expr = parse_sub_expression(opts, 3);
                left = make<ConditionalExpressionSyntax>(cond_pred, q, attrs, true_expr, colon, false_expr);
                continue;
            }
            if (!cond_pred->conditions.empty() && cond_pred->conditions[0].is_node()) {
                left = cond_pred->conditions[0].node()->expr;
            } else {
                left = make<BadExpressionSyntax>(left);
            }
            break;
        }

        if (kind == TokenKind::InsideKeyword) {
            int p = SyntaxFacts::get_precedence(SyntaxKind::InsideExpression);
            if (p < min_prec) break;
            Token inside = base_.consume();
            left = make<InsideExpressionSyntax>(left, inside, parse_range_list());
            continue;
        }

        if (kind == TokenKind::DistKeyword) {
            int p = SyntaxFacts::get_precedence(SyntaxKind::ExpressionOrDist);
            if (p < min_prec) break;
            left = make<ExpressionOrDistSyntax>(left, parse_dist_constraint_list());
            continue;
        }

        // Do not treat `*)` (attribute close) as a binary multiply operator
        if (kind == TokenKind::Star && base_.peek_kind_at(1) == TokenKind::CloseParenthesis)
            break;
        if (opts.in_constraint && kind == TokenKind::MinusArrow)
            break;

        SyntaxKind op_kind = (kind == TokenKind::LessThanEquals && opts.allow_assignment &&
                              min_prec <= 1 && !opts.disallow_less_than_equals)
            ? SyntaxKind::NonblockingAssignmentExpression
            : SyntaxFacts::get_binary_expression(kind);

        if (op_kind == SyntaxKind::Unknown) break;
        if (SyntaxFacts::is_assignment_operator(op_kind) && !opts.allow_assignment) break;

        int prec = SyntaxFacts::get_precedence(op_kind);
        if (prec == 0 || prec < min_prec) break;

        Token op_tok = base_.consume();
        auto op_attrs = parse_attributes();

        ExpressionSyntax* right = nullptr;
        if (SyntaxFacts::is_assignment_operator(op_kind) &&
            SyntaxFacts::is_possible_delay_or_event_control(base_.peek_kind())) {
            auto* timing = parse_timing_control();
            ExprOptions rhs_opts = opts;
            rhs_opts.allow_assignment = false;
            auto* rhs = parse_sub_expression(rhs_opts, 0);
            right = make<TimingControlExpressionSyntax>(timing, rhs);
        } else {
            bool is_assign = SyntaxFacts::is_assignment_operator(op_kind);
            int next_prec = (SyntaxFacts::is_right_associative(op_kind) || is_assign) ? prec : prec + 1;
            ExprOptions rhs_opts = opts;
            if (is_assign) rhs_opts.allow_assignment = false;
            right = parse_sub_expression(rhs_opts, next_prec);
        }

        left = make<BinaryExpressionSyntax>(op_kind, left, op_tok, op_attrs, right);
    }

    base_.leave_recursion();
    return left;
}

ExpressionSyntax* Parser::parse_prefix_expression(ExprOptions opts) {
    auto kind = base_.peek_kind();
    auto unary_kind = SyntaxFacts::get_unary_prefix_expression(kind);
    if (unary_kind != SyntaxKind::Unknown) {
        Token op_tok = base_.consume();
        auto attrs = parse_attributes();
        auto* operand = parse_sub_expression(opts, SyntaxFacts::get_precedence(unary_kind));
        return make<PrefixUnaryExpressionSyntax>(unary_kind, op_tok, attrs, operand);
    }

    if (kind == TokenKind::TaggedKeyword) {
        Token tagged = base_.consume();
        Token member = base_.expect(TokenKind::Identifier);
        auto pk = base_.peek_kind();
        ExpressionSyntax* expr = (SyntaxFacts::is_possible_expression(pk) &&
            pk != TokenKind::Semicolon && pk != TokenKind::Comma &&
            pk != TokenKind::CloseParenthesis && pk != TokenKind::CloseBrace &&
            pk != TokenKind::CloseBracket && pk != TokenKind::Colon)
            ? parse_sub_expression(opts, 15) : nullptr;
        return make<TaggedUnionExpressionSyntax>(tagged, member, expr);
    }

    return parse_postfix_expression(parse_primary_expression(), opts);
}

ExpressionSyntax* Parser::parse_primary_expression() {
    auto kind = base_.peek_kind();

    if (kind == TokenKind::IntegerBase)
        return parse_integer_vector_literal(Token::empty());

    if (kind == TokenKind::IntegerLiteral) {
        if (base_.peek_kind_at(1) == TokenKind::IntegerBase)
            return parse_integer_vector_literal(base_.consume());
        return make<LiteralExpressionSyntax>(SyntaxKind::IntegerLiteralExpression, base_.consume());
    }

    auto lit_kind = SyntaxFacts::get_literal_expression(kind);
    if (lit_kind != SyntaxKind::Unknown)
        return make<LiteralExpressionSyntax>(lit_kind, base_.consume());

    switch (kind) {
        case TokenKind::OpenParenthesis: {
            Token op = base_.consume();
            ExprOptions inner;
            inner.allow_assignment = true;
            inner.allow_min_typ_max = true;
            inner.disallow_less_than_equals = true;
            auto* e = parse_sub_expression(inner, 0);
            Token cp = base_.expect(TokenKind::CloseParenthesis);
            return make<ParenthesizedExpressionSyntax>(op, e, cp);
        }

        case TokenKind::OpenBrace:
            return parse_concatenation_or_streaming();

        case TokenKind::ApostropheOpenBrace:
            return make<AssignmentPatternExpressionSyntax>(nullptr, parse_assignment_pattern());

        case TokenKind::SignedKeyword:
        case TokenKind::UnsignedKeyword:
        case TokenKind::ConstKeyword:
            if (base_.peek_kind_at(1) == TokenKind::Apostrophe) {
                Token kw = base_.consume();
                Token ap = base_.consume();
                return make<SignedCastExpressionSyntax>(kw, ap, parse_parenthesized_expression());
            }
            break;

        case TokenKind::NewKeyword:
            return parse_new_expression(nullptr);

        case TokenKind::TypeKeyword: {
            auto* tr = parse_type_reference();
            if (base_.peek_kind() == TokenKind::ApostropheOpenBrace)
                return make<AssignmentPatternExpressionSyntax>(tr, parse_assignment_pattern());
            return tr;
        }

        case TokenKind::DefaultKeyword:
            return make<LiteralExpressionSyntax>(SyntaxKind::DefaultPatternKeyExpression, base_.consume());

        case TokenKind::Identifier:
        case TokenKind::SystemIdentifier:
        case TokenKind::UnitSystemName:
        case TokenKind::RootSystemName:
        case TokenKind::LocalKeyword:
        case TokenKind::ThisKeyword:
        case TokenKind::SuperKeyword: {
            auto* name = parse_name(NameOptions::ExpectingExpression);
            if (name->kind == SyntaxKind::ScopedName) {
                auto* sn = static_cast<ScopedNameSyntax*>(name);
                if (sn->right && sn->right->kind == SyntaxKind::ConstructorName)
                    return parse_new_expression(name);
            }
            if (base_.peek_kind() == TokenKind::ApostropheOpenBrace)
                return make<AssignmentPatternExpressionSyntax>(make<NamedTypeSyntax>(name), parse_assignment_pattern());
            return name;
        }

        default:
            break;
    }

    if (SyntaxFacts::get_integer_type(kind) != SyntaxKind::Unknown ||
        SyntaxFacts::get_keyword_type(kind) != SyntaxKind::Unknown ||
        kind == TokenKind::StructKeyword || kind == TokenKind::UnionKeyword ||
        kind == TokenKind::EnumKeyword) {
        auto* dt = parse_data_type(false);
        if (base_.peek_kind() == TokenKind::ApostropheOpenBrace)
            return make<AssignmentPatternExpressionSyntax>(dt, parse_assignment_pattern());
        return dt;
    }

    auto loc = base_.peek().location;
    base_.add_diag(DiagCode::ExpectedExpression, loc);
    return make<LiteralExpressionSyntax>(
        SyntaxKind::IntegerLiteralExpression,
        Token::create_missing(TokenKind::IntegerLiteral, loc));
}

ExpressionSyntax* Parser::parse_postfix_expression(ExpressionSyntax* expr, ExprOptions opts) {
    while (true) {
        switch (base_.peek_kind()) {
            case TokenKind::OpenBracket: {
                auto k1 = base_.peek_kind_at(1);
                if (k1 == TokenKind::Star || k1 == TokenKind::MinusArrow || k1 == TokenKind::Equals)
                    return expr;
                if (opts.in_sequence && k1 == TokenKind::Plus && base_.peek_kind_at(2) == TokenKind::CloseBracket)
                    return expr;
                expr = make<ElementSelectExpressionSyntax>(expr, parse_element_select());
                break;
            }

            case TokenKind::Dot: {
                Token dot = base_.consume();
                if (base_.peek_kind() == TokenKind::NewKeyword && is_name(expr->kind)) {
                    auto* scoped = make<ScopedNameSyntax>(
                        static_cast<NameSyntax*>(expr), dot,
                        make<KeywordNameSyntax>(SyntaxKind::ConstructorName, base_.consume()));
                    return parse_new_expression(scoped);
                }
                Token member_name = SyntaxFacts::get_keyword_name_expression(base_.peek_kind()) != SyntaxKind::Unknown
                    ? base_.consume()
                    : base_.expect(TokenKind::Identifier);
                expr = make<MemberAccessExpressionSyntax>(expr, dot, member_name);
                break;
            }

            case TokenKind::OpenParenthesis:
                if (base_.peek_kind_at(1) == TokenKind::Star) {
                    auto attrs = parse_attributes();
                    ArgumentListSyntax* args = base_.peek_kind() == TokenKind::OpenParenthesis ? parse_argument_list() : nullptr;
                    expr = make<InvocationExpressionSyntax>(expr, attrs, args);
                } else {
                    expr = make<InvocationExpressionSyntax>(
                        expr, SyntaxList<AttributeInstanceSyntax>::empty_list(), parse_argument_list());
                }
                break;

            case TokenKind::Apostrophe: {
                Token ap = base_.consume();
                expr = make<CastExpressionSyntax>(expr, ap, parse_parenthesized_expression());
                break;
            }

            case TokenKind::WithKeyword:
                if (base_.peek_kind_at(1) == TokenKind::OpenParenthesis ||
                    base_.peek_kind_at(1) == TokenKind::OpenBrace) {
                    Token with_kw = base_.consume();
                    ParenExpressionListSyntax* paren_args = nullptr;
                    if (base_.peek_kind() == TokenKind::OpenParenthesis) {
                        Token op = base_.consume();
                        auto list = parse_expression_list(TokenKind::CloseParenthesis);
                        Token cp = base_.expect(TokenKind::CloseParenthesis);
                        paren_args = make<ParenExpressionListSyntax>(op, list, cp);
                    }
                    ConstraintBlockSyntax* constraints = base_.peek_kind() == TokenKind::OpenBrace
                        ? parse_constraint_block() : nullptr;
                    expr = make<ArrayOrRandomizeMethodExpressionSyntax>(expr, with_kw, paren_args, constraints);
                    break;
                }
                return expr;

            case TokenKind::DoublePlus:
            case TokenKind::DoubleMinus: {
                auto post_kind = SyntaxFacts::get_unary_postfix_expression(base_.peek_kind());
                expr = make<PostfixUnaryExpressionSyntax>(
                    post_kind, expr, SyntaxList<AttributeInstanceSyntax>::empty_list(), base_.consume());
                break;
            }

            default:
                return expr;
        }
    }
}

IntegerVectorExpressionSyntax* Parser::parse_integer_vector_literal(const Token& size) {
    Token base_tok = base_.expect(TokenKind::IntegerBase);
    std::vector<Token> digit_toks;

    while (SyntaxFacts::is_possible_vector_digit(base_.peek_kind())) {
        Token tok = base_.consume();
        if (base_tok.numeric_flags.has_base() &&
            base_tok.numeric_flags.base() == LiteralBase::Hex &&
            tok.kind == TokenKind::RealLiteral) {
            size_t split = tok.raw_text.find_first_of("+-");
            if (split != std::string_view::npos) {
                digit_toks.emplace_back(TokenKind::Identifier, tok.raw_text.substr(0, split),
                                        tok.location, tok.trivia);
                base_.split_and_push_trailing(tok, split);
                break;
            }
        }
        digit_toks.push_back(tok);
        if (!base_.peek().trivia.empty()) break;
    }

    Token value;
    if (digit_toks.empty()) {
        auto loc = base_tok.range().end;
        base_.add_diag(DiagCode::ExpectedVectorDigits, loc);
        value = Token::create_missing(TokenKind::IntegerLiteral, loc);
    } else {
        NumberParser np(base_.arena(), base_.diagnostics());
        np.start_vector(base_tok, size.is_empty() ? nullptr : &size);
        for (size_t i = 0; i < digit_toks.size(); i++)
            np.append(digit_toks[i], i == 0);
        value = np.finish_value(digit_toks[0], digit_toks.size() == 1);
    }

    return make<IntegerVectorExpressionSyntax>(size, base_tok, value);
}

PrimaryExpressionSyntax* Parser::parse_concatenation_or_streaming() {
    Token ob = base_.expect(TokenKind::OpenBrace);
    if (base_.peek_kind() == TokenKind::CloseBrace)
        return make<EmptyQueueExpressionSyntax>(ob, base_.consume());

    if (base_.peek_kind() == TokenKind::LeftShift || base_.peek_kind() == TokenKind::RightShift) {
        Token op_tok = base_.consume();
        ExpressionSyntax* slice_size = nullptr;
        if (base_.peek_kind() != TokenKind::OpenBrace) {
            auto k = base_.peek_kind();
            slice_size = (SyntaxFacts::get_integer_type(k) != SyntaxKind::Unknown ||
                          SyntaxFacts::get_keyword_type(k) != SyntaxKind::Unknown)
                ? static_cast<ExpressionSyntax*>(parse_data_type(false))
                : parse_expression();
        }
        Token inner_ob = base_.expect(TokenKind::OpenBrace);
        std::vector<SyntaxElement<StreamExpressionSyntax>> exprs;
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseBrace) {
            auto* e = parse_expression();
            StreamExpressionWithRangeSyntax* with_range = nullptr;
            if (base_.peek_kind() == TokenKind::WithKeyword) {
                Token wk = base_.consume();
                with_range = make<StreamExpressionWithRangeSyntax>(wk, parse_element_select());
            }
            exprs.emplace_back(make<StreamExpressionSyntax>(e, with_range));
            if (auto comma = base_.consume_if(TokenKind::Comma)) exprs.emplace_back(*comma);
            else break;
        }
        Token inner_cb = base_.expect(TokenKind::CloseBrace);
        Token cb = base_.expect(TokenKind::CloseBrace);
        return make<StreamingConcatenationExpressionSyntax>(ob, op_tok, slice_size, inner_ob,
                                                            make_sep_list(exprs), inner_cb, cb);
    }

    auto* first = parse_expression();
    if (base_.peek_kind() == TokenKind::OpenBrace) {
        Token iob = base_.consume();
        auto items = parse_expression_list(TokenKind::CloseBrace);
        Token icb = base_.expect(TokenKind::CloseBrace);
        auto* concat = make<ConcatenationExpressionSyntax>(iob, items, icb);
        return make<MultipleConcatenationExpressionSyntax>(ob, first, concat, base_.expect(TokenKind::CloseBrace));
    }

    std::vector<SyntaxElement<ExpressionSyntax>> list;
    list.emplace_back(first);
    while (auto comma = base_.consume_if(TokenKind::Comma)) {
        list.emplace_back(*comma);
        if (base_.peek_kind() == TokenKind::CloseBrace) break;
        list.emplace_back(parse_expression());
    }
    return make<ConcatenationExpressionSyntax>(ob, make_sep_list(list), base_.expect(TokenKind::CloseBrace));
}

AssignmentPatternSyntax* Parser::parse_assignment_pattern() {
    Token ob = base_.expect(TokenKind::ApostropheOpenBrace);
    if (base_.peek_kind() == TokenKind::CloseBrace)
        return make<SimpleAssignmentPatternSyntax>(ob, SeparatedSyntaxList<ExpressionSyntax>::empty_list(), base_.consume());

    auto* first = parse_expression();

    if (base_.peek_kind() == TokenKind::OpenBrace) {
        Token iob = base_.consume();
        auto items = parse_expression_list(TokenKind::CloseBrace);
        Token icb = base_.expect(TokenKind::CloseBrace);
        Token cb = base_.expect(TokenKind::CloseBrace);
        return make<ReplicatedAssignmentPatternSyntax>(ob, first, iob, items, icb, cb);
    }

    if (base_.peek_kind() == TokenKind::Colon) {
        Token col = base_.consume();
        auto* first_val = parse_expression();
        std::vector<SyntaxElement<AssignmentPatternItemSyntax>> items;
        items.emplace_back(make<AssignmentPatternItemSyntax>(first, col, first_val));
        while (auto comma = base_.consume_if(TokenKind::Comma)) {
            items.emplace_back(*comma);
            if (base_.peek_kind() == TokenKind::CloseBrace) break;
            auto* k = parse_expression();
            Token c = base_.expect(TokenKind::Colon);
            auto* v = parse_expression();
            items.emplace_back(make<AssignmentPatternItemSyntax>(k, c, v));
        }
        return make<StructuredAssignmentPatternSyntax>(ob, make_sep_list(items), base_.expect(TokenKind::CloseBrace));
    }

    std::vector<SyntaxElement<ExpressionSyntax>> simple;
    simple.emplace_back(first);
    while (auto comma = base_.consume_if(TokenKind::Comma)) {
        simple.emplace_back(*comma);
        if (base_.peek_kind() == TokenKind::CloseBrace) break;
        simple.emplace_back(parse_expression());
    }
    return make<SimpleAssignmentPatternSyntax>(ob, make_sep_list(simple), base_.expect(TokenKind::CloseBrace));
}

ExpressionSyntax* Parser::parse_new_expression(NameSyntax* scoped) {
    NameSyntax* new_name = scoped
        ? scoped
        : static_cast<NameSyntax*>(make<KeywordNameSyntax>(SyntaxKind::ConstructorName, base_.expect(TokenKind::NewKeyword)));

    switch (base_.peek_kind()) {
        case TokenKind::OpenBracket: {
            Token ob = base_.consume();
            auto* sz = parse_expression();
            Token cb = base_.expect(TokenKind::CloseBracket);
            auto* init = base_.peek_kind() == TokenKind::OpenParenthesis ? parse_parenthesized_expression() : nullptr;
            return make<NewArrayExpressionSyntax>(new_name, ob, sz, cb, init);
        }
        case TokenKind::OpenParenthesis:
            if (base_.peek_kind_at(1) == TokenKind::DefaultKeyword &&
                base_.peek_kind_at(2) == TokenKind::CloseParenthesis) {
                Token op = base_.consume();
                Token def = base_.consume();
                Token cp = base_.consume();
                return make<SuperNewDefaultedArgsExpressionSyntax>(new_name, op, def, cp);
            }
            return make<NewClassExpressionSyntax>(new_name, parse_argument_list());
        default: {
            auto k = base_.peek_kind();
            if (SyntaxFacts::is_possible_expression(k) &&
                k != TokenKind::Semicolon && k != TokenKind::Comma &&
                k != TokenKind::CloseParenthesis && k != TokenKind::CloseBrace &&
                k != TokenKind::CloseBracket && k != TokenKind::Colon) {
                return make<CopyClassExpressionSyntax>(new_name, parse_expression());
            }
            return make<NewClassExpressionSyntax>(new_name, nullptr);
        }
    }
}

ParenthesizedExpressionSyntax* Parser::parse_parenthesized_expression() {
    Token op = base_.expect(TokenKind::OpenParenthesis);
    auto* e = parse_expression();
    Token cp = base_.expect(TokenKind::CloseParenthesis);
    return make<ParenthesizedExpressionSyntax>(op, e, cp);
}

ArgumentListSyntax* Parser::parse_argument_list() {
    Token op = base_.expect(TokenKind::OpenParenthesis);
    std::vector<SyntaxElement<ArgumentSyntax>> args;
    if (base_.peek_kind() != TokenKind::CloseParenthesis) {
        while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseParenthesis) {
            if (base_.peek_kind() == TokenKind::Comma) {
                args.emplace_back(make<EmptyArgumentSyntax>(Token::empty()));
                args.emplace_back(base_.consume());
                if (base_.peek_kind() == TokenKind::CloseParenthesis) {
                    args.emplace_back(make<EmptyArgumentSyntax>(Token::empty()));
                    break;
                }
                continue;
            }
            if (base_.peek_kind() == TokenKind::Dot) {
                Token dot = base_.consume();
                Token name = base_.expect(TokenKind::Identifier);
                Token aop = base_.expect(TokenKind::OpenParenthesis);
                PropertyExprSyntax* e = base_.peek_kind() == TokenKind::CloseParenthesis ? nullptr : parse_property_expr();
                Token acp = base_.expect(TokenKind::CloseParenthesis);
                args.emplace_back(make<NamedArgumentSyntax>(dot, name, aop, e, acp));
            } else if (base_.peek_kind() == TokenKind::DefaultKeyword) {
                auto* id = make<KeywordNameSyntax>(SyntaxKind::IdentifierName, base_.consume());
                auto* seq = make<SimpleSequenceExprSyntax>(id, nullptr);
                args.emplace_back(make<OrderedArgumentSyntax>(make<SimplePropertyExprSyntax>(seq)));
            } else if (base_.peek_kind() == TokenKind::PosEdgeKeyword ||
                       base_.peek_kind() == TokenKind::NegEdgeKeyword ||
                       base_.peek_kind() == TokenKind::EdgeKeyword) {
                auto* ev = parse_event_expression_no_comma();
                auto* ec = make<EventControlWithExpressionSyntax>(Token::empty(), ev);
                args.emplace_back(make<OrderedArgumentSyntax>(make<ClockingPropertyExprSyntax>(ec, nullptr)));
            } else if (base_.peek_kind() == TokenKind::At &&
                       (base_.peek_kind_at(1) == TokenKind::OpenParenthesis ||
                        base_.peek_kind_at(1) == TokenKind::Identifier ||
                        base_.peek_kind_at(1) == TokenKind::SystemIdentifier)) {
                // Distinguish `@(posedge clk)` standalone event arg (followed by `,` or `)`)
                // from `@(posedge clk) prop_expr` clocking property arg.
                auto* clk = parse_event_control();
                if (base_.peek_kind() == TokenKind::Comma || base_.peek_kind() == TokenKind::CloseParenthesis) {
                    args.emplace_back(make<OrderedArgumentSyntax>(make<ClockingPropertyExprSyntax>(clk, nullptr)));
                } else {
                    args.emplace_back(make<OrderedArgumentSyntax>(make<ClockingPropertyExprSyntax>(clk, parse_property_expr())));
                }
            } else {
                args.emplace_back(make<OrderedArgumentSyntax>(parse_property_expr()));
            }
            if (auto comma = base_.consume_if(TokenKind::Comma)) {
                args.emplace_back(*comma);
                if (base_.peek_kind() == TokenKind::CloseParenthesis) {
                    args.emplace_back(make<EmptyArgumentSyntax>(Token::empty()));
                    break;
                }
            } else {
                break;
            }
        }
    }
    return make<ArgumentListSyntax>(op, make_sep_list(args), base_.expect(TokenKind::CloseParenthesis));
}

SeparatedSyntaxList<ExpressionSyntax> Parser::parse_expression_list(TokenKind end_kind) {
    std::vector<SyntaxElement<ExpressionSyntax>> list;
    while (!base_.is_at_end() && base_.peek_kind() != end_kind) {
        list.emplace_back(parse_expression());
        if (auto comma = base_.consume_if(TokenKind::Comma)) list.emplace_back(*comma);
        else break;
    }
    return make_sep_list(list);
}

RangeListSyntax* Parser::parse_range_list() {
    Token ob = base_.expect(TokenKind::OpenBrace);
    std::vector<SyntaxElement<ExpressionSyntax>> ranges;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseBrace) {
        ranges.emplace_back(parse_value_range_element());
        if (auto comma = base_.consume_if(TokenKind::Comma)) ranges.emplace_back(*comma);
        else break;
    }
    // The node-only iterator hides a dangling separator. Preserve it for
    // round-tripping but reject the missing operand before elaboration.
    if (ranges.empty() || !ranges.back().is_node())
        base_.add_diag(DiagCode::ExpectedExpression, base_.peek().location);
    return make<RangeListSyntax>(ob, make_sep_list(ranges), base_.expect(TokenKind::CloseBrace));
}

ExpressionSyntax* Parser::parse_value_range_element() {
    if (base_.peek_kind() == TokenKind::OpenBracket) {
        Token ob = base_.consume();
        auto* l = parse_expression();
        auto pk = base_.peek_kind();
        Token op = (pk == TokenKind::Colon || pk == TokenKind::PlusDivMinus || pk == TokenKind::PlusModMinus)
            ? base_.consume() : base_.expect(TokenKind::Colon);
        auto* r = parse_expression();
        return make<ValueRangeExpressionSyntax>(ob, l, op, r, base_.expect(TokenKind::CloseBracket));
    }
    return parse_expression();
}

DistConstraintListSyntax* Parser::parse_dist_constraint_list() {
    Token dist = base_.expect(TokenKind::DistKeyword);
    Token ob = base_.expect(TokenKind::OpenBrace);
    std::vector<SyntaxElement<DistItemBaseSyntax>> items;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseBrace) {
        if (base_.peek_kind() == TokenKind::DefaultKeyword) {
            Token def = base_.consume();
            items.emplace_back(make<DefaultDistItemSyntax>(def, parse_dist_weight()));
        } else {
            auto* val = parse_value_range_element();
            items.emplace_back(make<DistItemSyntax>(val, parse_dist_weight()));
        }
        if (auto comma = base_.consume_if(TokenKind::Comma)) items.emplace_back(*comma);
        else break;
    }
    return make<DistConstraintListSyntax>(dist, ob, make_sep_list(items), base_.expect(TokenKind::CloseBrace));
}

DistWeightSyntax* Parser::parse_dist_weight() {
    auto pk = base_.peek_kind();
    if (pk == TokenKind::ColonEquals || pk == TokenKind::ColonSlash) {
        Token op = base_.consume();
        return make<DistWeightSyntax>(op, Token::empty(), parse_expression());
    }
    return nullptr;
}

ConditionalPredicateSyntax* Parser::parse_conditional_predicate() {
    auto* first = parse_sub_expression({}, 4);
    auto* pred = parse_conditional_predicate_rest(first);
    if (base_.peek_kind() == TokenKind::Question) {
        Token q = base_.consume();
        auto attrs = parse_attributes();
        ExprOptions true_opts;
        true_opts.allow_min_typ_max = false;
        auto* true_expr = parse_sub_expression(true_opts, 0);
        Token colon = base_.expect(TokenKind::Colon);
        auto* false_expr = parse_sub_expression({}, 3);
        auto* cond_expr = make<ConditionalExpressionSyntax>(pred, q, attrs, true_expr, colon, false_expr);
        return parse_conditional_predicate_rest(cond_expr);
    }
    return pred;
}

ConditionalPredicateSyntax* Parser::parse_conditional_predicate_rest(ExpressionSyntax* first) {
    std::vector<SyntaxElement<ConditionalPatternSyntax>> conds;
    conds.emplace_back(make<ConditionalPatternSyntax>(first, parse_matches_clause()));
    while (auto amp = base_.consume_if(TokenKind::TripleAnd)) {
        conds.emplace_back(*amp);
        auto* e = parse_sub_expression({}, 4);
        conds.emplace_back(make<ConditionalPatternSyntax>(e, parse_matches_clause()));
    }
    return make<ConditionalPredicateSyntax>(make_sep_list(conds));
}

MatchesClauseSyntax* Parser::parse_matches_clause() {
    if (base_.peek_kind() == TokenKind::MatchesKeyword) {
        Token m = base_.consume();
        return make<MatchesClauseSyntax>(m, parse_pattern());
    }
    return nullptr;
}

PatternSyntax* Parser::parse_pattern() {
    switch (base_.peek_kind()) {
        case TokenKind::Dot:
            if (base_.peek_kind_at(1) == TokenKind::Star) {
                Token d = base_.consume();
                Token s = base_.consume();
                return make<WildcardPatternSyntax>(d, s);
            } else {
                Token d = base_.consume();
                return make<VariablePatternSyntax>(d, base_.expect(TokenKind::Identifier));
            }
        case TokenKind::TaggedKeyword: {
            Token t = base_.consume();
            Token id = base_.expect(TokenKind::Identifier);
            auto pk = base_.peek_kind();
            PatternSyntax* sub = (SyntaxFacts::is_possible_pattern(pk) &&
                pk != TokenKind::Colon && pk != TokenKind::Comma &&
                pk != TokenKind::CloseParenthesis && pk != TokenKind::CloseBrace &&
                pk != TokenKind::Question && pk != TokenKind::TripleAnd)
                ? parse_pattern() : nullptr;
            return make<TaggedPatternSyntax>(t, id, sub);
        }
        case TokenKind::ApostropheOpenBrace:
            return parse_structure_pattern();
        case TokenKind::OpenParenthesis: {
            Token op = base_.consume();
            auto* p = parse_pattern();
            Token cp = base_.expect(TokenKind::CloseParenthesis);
            return make<ParenthesizedPatternSyntax>(op, p, cp);
        }
        default:
            return make<ExpressionPatternSyntax>(parse_sub_expression({}, 4));
    }
}

StructurePatternSyntax* Parser::parse_structure_pattern() {
    Token ob = base_.consume();
    std::vector<SyntaxElement<StructurePatternMemberSyntax>> members;
    while (!base_.is_at_end() && base_.peek_kind() != TokenKind::CloseBrace) {
        if (base_.peek_kind() == TokenKind::Identifier && base_.peek_kind_at(1) == TokenKind::Colon) {
            Token id = base_.consume();
            Token col = base_.consume();
            members.emplace_back(make<NamedStructurePatternMemberSyntax>(id, col, parse_pattern()));
        } else {
            members.emplace_back(make<OrderedStructurePatternMemberSyntax>(parse_pattern()));
        }
        if (auto comma = base_.consume_if(TokenKind::Comma)) members.emplace_back(*comma);
        else break;
    }
    return make<StructurePatternSyntax>(ob, make_sep_list(members), base_.expect(TokenKind::CloseBrace));
}

TimingControlSyntax* Parser::parse_timing_control() {
    switch (base_.peek_kind()) {
        case TokenKind::Hash:
            if (base_.peek_kind_at(1) == TokenKind::OneStep) {
                Token h = base_.consume();
                Token os = base_.consume();
                return make<OneStepDelaySyntax>(h, os);
            } else {
                Token h = base_.consume();
                return make<DelaySyntax>(SyntaxKind::DelayControl, h, parse_delay_value());
            }
        case TokenKind::DoubleHash: {
            Token dh = base_.consume();
            return make<DelaySyntax>(SyntaxKind::CycleDelay, dh, parse_delay_value());
        }
        case TokenKind::At:
            return parse_event_control();
        case TokenKind::RepeatKeyword: {
            Token rep = base_.consume();
            Token op = base_.expect(TokenKind::OpenParenthesis);
            auto* e = parse_expression();
            Token cp = base_.expect(TokenKind::CloseParenthesis);
            TimingControlSyntax* ec = base_.peek_kind() == TokenKind::At ? parse_event_control() : nullptr;
            return make<RepeatedEventControlSyntax>(rep, op, e, cp, ec);
        }
        default: {
            auto loc = base_.peek().location;
            return make<DelaySyntax>(
                SyntaxKind::DelayControl,
                Token::create_missing(TokenKind::Hash, loc),
                make<LiteralExpressionSyntax>(SyntaxKind::IntegerLiteralExpression,
                                              Token::create_missing(TokenKind::IntegerLiteral, loc)));
        }
    }
}

TimingControlSyntax* Parser::parse_event_control() {
    Token at = base_.expect(TokenKind::At);
    if (base_.peek_kind() == TokenKind::Star)
        return make<ImplicitEventControlSyntax>(at, Token::empty(), base_.consume(), Token::empty());
    if (base_.peek_kind() == TokenKind::OpenParenthesis) {
        if (base_.peek_kind_at(1) == TokenKind::Star && base_.peek_kind_at(2) == TokenKind::CloseParenthesis) {
            Token op = base_.consume();
            Token st = base_.consume();
            Token cp = base_.consume();
            return make<ImplicitEventControlSyntax>(at, op, st, cp);
        }
        Token op = base_.consume();
        auto* inner = parse_event_expression();
        Token cp = base_.expect(TokenKind::CloseParenthesis);
        return make<EventControlWithExpressionSyntax>(at, make<ParenthesizedEventExpressionSyntax>(op, inner, cp));
    }
    if (base_.peek_kind() == TokenKind::SystemIdentifier)
        return make<EventControlSyntax>(at, make<SystemNameSyntax>(base_.consume()));
    return make<EventControlSyntax>(at, parse_name());
}

EventExpressionSyntax* Parser::parse_event_expression() {
    auto* left = parse_primary_event_expression();
    while (base_.peek_kind() == TokenKind::OrKeyword || base_.peek_kind() == TokenKind::Comma) {
        Token op = base_.consume();
        auto* right = parse_primary_event_expression();
        left = make<BinaryEventExpressionSyntax>(left, op, right);
    }
    return left;
}

EventExpressionSyntax* Parser::parse_event_expression_no_comma() {
    auto* left = parse_primary_event_expression();
    while (base_.peek_kind() == TokenKind::OrKeyword) {
        Token op = base_.consume();
        auto* right = parse_primary_event_expression();
        left = make<BinaryEventExpressionSyntax>(left, op, right);
    }
    return left;
}

bool Parser::is_parenthesized_event_expr(bool in_event_control) {
    if (base_.peek_kind() != TokenKind::OpenParenthesis) return false;
    int depth = 0;
    bool has_event_op = false;
    bool has_disqualifying = false;
    size_t i = 0;
    while (true) {
        auto k = base_.peek_kind_at(i);
        if (k == TokenKind::EndOfFile) return false;
        if (k == TokenKind::OpenParenthesis) {
            ++depth;
        } else if (k == TokenKind::CloseParenthesis) {
            --depth;
            if (depth == 0) {
                if (has_disqualifying) return false;
                auto after = base_.peek_kind_at(i + 1);
                // If followed by an expression operator (like `&&`, `||`, `+`, `==`, `?`),
                // this `(...)` is a parenthesized value expression (e.g. `@((a) && (b))`), not an event!
                if (SyntaxFacts::get_binary_expression(after) != SyntaxKind::Unknown ||
                    after == TokenKind::Question || after == TokenKind::Dot ||
                    after == TokenKind::OpenBracket)
                    return false;
                if (in_event_control) {
                    return has_event_op || after == TokenKind::OrKeyword || after == TokenKind::Comma ||
                           after == TokenKind::CloseParenthesis;
                }
                return has_event_op;
            }
        } else if (depth >= 1) {
            if (k == TokenKind::PosEdgeKeyword || k == TokenKind::NegEdgeKeyword ||
                k == TokenKind::EdgeKeyword || k == TokenKind::IffKeyword) {
                has_event_op = true;
            } else if (in_event_control && (k == TokenKind::OrKeyword || k == TokenKind::Comma)) {
                has_event_op = true;
            } else if (!in_event_control &&
                       (k == TokenKind::DoubleHash || k == TokenKind::AndKeyword ||
                        k == TokenKind::IntersectKeyword || k == TokenKind::WithinKeyword ||
                        k == TokenKind::ThroughoutKeyword || k == TokenKind::FirstMatchKeyword ||
                        k == TokenKind::OrMinusArrow || k == TokenKind::OrEqualsArrow ||
                        k == TokenKind::HashMinusHash || k == TokenKind::HashEqualsHash)) {
                has_disqualifying = true;
            }
        }
        ++i;
    }
}

EventExpressionSyntax* Parser::parse_primary_event_expression() {
    if (base_.peek_kind() == TokenKind::OpenParenthesis && is_parenthesized_event_expr(true)) {
        Token op = base_.consume();
        auto* inner = parse_event_expression();
        Token cp = base_.expect(TokenKind::CloseParenthesis);
        return make<ParenthesizedEventExpressionSyntax>(op, inner, cp);
    }
    auto pk = base_.peek_kind();
    Token edge = (pk == TokenKind::PosEdgeKeyword || pk == TokenKind::NegEdgeKeyword || pk == TokenKind::EdgeKeyword)
        ? base_.consume() : Token::empty();
    auto* expr = parse_expression();
    IffEventClauseSyntax* iff = nullptr;
    if (base_.peek_kind() == TokenKind::IffKeyword) {
        Token ik = base_.consume();
        iff = make<IffEventClauseSyntax>(ik, parse_expression());
    }
    return make<SignalEventExpressionSyntax>(edge, expr, iff);
}

PropertySpecSyntax* Parser::parse_property_spec() {
    TimingControlSyntax* clocking = base_.peek_kind() == TokenKind::At ? parse_event_control() : nullptr;
    DisableIffSyntax* disable = nullptr;
    if (base_.peek_kind() == TokenKind::DisableKeyword && base_.peek_kind_at(1) == TokenKind::IffKeyword) {
        Token dis = base_.consume();
        Token iff = base_.consume();
        Token op = base_.expect(TokenKind::OpenParenthesis);
        auto* e = parse_expression();
        Token cp = base_.expect(TokenKind::CloseParenthesis);
        disable = make<DisableIffSyntax>(dis, iff, op, e, cp);
    }
    return make<PropertySpecSyntax>(clocking, disable, parse_property_expr());
}

PropertyExprSyntax* Parser::parse_property_expr() {
    return parse_property_sub_expr(0);
}

PropertyExprSyntax* Parser::parse_property_sub_expr(int min_prec) {
    if (!base_.enter_recursion())
        return make<SimplePropertyExprSyntax>(parse_sequence_expr());

    PropertyExprSyntax* left = parse_property_prefix();
    while (true) {
        auto bin_kind = SyntaxFacts::get_binary_property_expr(base_.peek_kind());
        if (bin_kind == SyntaxKind::Unknown) break;
        int prec = SyntaxFacts::get_precedence(bin_kind);
        if (prec == 0 || prec < min_prec) break;
        Token op = base_.consume();
        int next_prec = SyntaxFacts::is_right_associative(bin_kind) ? prec : prec + 1;
        auto* right = parse_property_sub_expr(next_prec);
        left = make<BinaryPropertyExprSyntax>(bin_kind, left, op, right);
    }
    base_.leave_recursion();
    return left;
}

bool Parser::is_property_expr_start_at(size_t idx) {
    auto k = base_.peek_kind_at(idx);
    switch (k) {
        case TokenKind::NotKeyword:
        case TokenKind::StrongKeyword:
        case TokenKind::WeakKeyword:
        case TokenKind::NextTimeKeyword:
        case TokenKind::SNextTimeKeyword:
        case TokenKind::AlwaysKeyword:
        case TokenKind::SAlwaysKeyword:
        case TokenKind::EventuallyKeyword:
        case TokenKind::SEventuallyKeyword:
        case TokenKind::AcceptOnKeyword:
        case TokenKind::RejectOnKeyword:
        case TokenKind::SyncAcceptOnKeyword:
        case TokenKind::SyncRejectOnKeyword:
        case TokenKind::IfKeyword:
        case TokenKind::CaseKeyword:
            return true;
        case TokenKind::OpenParenthesis:
            return is_parenthesized_property_expr(idx);
        default:
            return false;
    }
}

bool Parser::is_parenthesized_property_expr(size_t start_idx) {
    if (base_.peek_kind_at(start_idx) != TokenKind::OpenParenthesis) return false;
    int depth = 0;
    bool has_prop_op = false;
    bool has_seq_only_op = false;
    size_t i = start_idx;
    while (true) {
        auto k = base_.peek_kind_at(i);
        if (k == TokenKind::EndOfFile) return false;
        if (k == TokenKind::OpenParenthesis) {
            ++depth;
        } else if (k == TokenKind::CloseParenthesis) {
            --depth;
            if (depth == 0) {
                auto after = base_.peek_kind_at(i + 1);
                if (after == TokenKind::OpenBracket) {
                    auto ak1 = base_.peek_kind_at(i + 2);
                    if (ak1 == TokenKind::Star || ak1 == TokenKind::MinusArrow || ak1 == TokenKind::Equals ||
                        (ak1 == TokenKind::Plus && base_.peek_kind_at(i + 3) == TokenKind::CloseBracket))
                        return false; // Repetition applies to sequence_expr, not property_expr
                }
                if (after == TokenKind::DoubleHash || after == TokenKind::IntersectKeyword ||
                    after == TokenKind::WithinKeyword || after == TokenKind::ThroughoutKeyword)
                    return false; // Sequence binary operator follows -> parse as ParenthesizedSequenceExpr
                return has_prop_op && !has_seq_only_op;
            }
        } else if (depth >= 1) {
            if (k != TokenKind::AndKeyword && k != TokenKind::OrKeyword &&
                SyntaxFacts::get_binary_property_expr(k) != SyntaxKind::Unknown) {
                has_prop_op = true;
            } else {
                switch (k) {
                    case TokenKind::NotKeyword:
                    case TokenKind::StrongKeyword:
                    case TokenKind::WeakKeyword:
                    case TokenKind::NextTimeKeyword:
                    case TokenKind::SNextTimeKeyword:
                    case TokenKind::AlwaysKeyword:
                    case TokenKind::SAlwaysKeyword:
                    case TokenKind::EventuallyKeyword:
                    case TokenKind::SEventuallyKeyword:
                    case TokenKind::AcceptOnKeyword:
                    case TokenKind::RejectOnKeyword:
                    case TokenKind::SyncAcceptOnKeyword:
                    case TokenKind::SyncRejectOnKeyword:
                    case TokenKind::IfKeyword:
                    case TokenKind::CaseKeyword:
                        has_prop_op = true;
                        break;
                    case TokenKind::PosEdgeKeyword:
                    case TokenKind::NegEdgeKeyword:
                    case TokenKind::EdgeKeyword:
                        if (depth == 1) {
                            has_prop_op = false;
                            has_seq_only_op = true;
                        }
                        break;
                    default:
                        break;
                }
            }
        }
        ++i;
    }
}

bool Parser::is_parenthesized_sequence_expr() {
    if (base_.peek_kind() != TokenKind::OpenParenthesis) return false;
    int depth = 0;
    bool has_seq_op = false;
    size_t i = 0;
    while (true) {
        auto k = base_.peek_kind_at(i);
        if (k == TokenKind::EndOfFile) return false;
        if (k == TokenKind::OpenParenthesis) {
            ++depth;
        } else if (k == TokenKind::CloseParenthesis) {
            --depth;
            if (depth == 0) {
                auto after = base_.peek_kind_at(i + 1);
                if (after == TokenKind::OpenBracket) {
                    auto ak1 = base_.peek_kind_at(i + 2);
                    if (ak1 == TokenKind::Star || ak1 == TokenKind::MinusArrow || ak1 == TokenKind::Equals ||
                        (ak1 == TokenKind::Plus && base_.peek_kind_at(i + 3) == TokenKind::CloseBracket))
                        return true;
                }
                if (has_seq_op) return true;
                return false;
            }
        } else if (depth >= 1 && k == TokenKind::OpenBracket) {
            auto k1 = base_.peek_kind_at(i + 1);
            if (k1 == TokenKind::Star || k1 == TokenKind::MinusArrow || k1 == TokenKind::Equals ||
                (k1 == TokenKind::Plus && base_.peek_kind_at(i + 2) == TokenKind::CloseBracket)) {
                has_seq_op = true;
            }
        } else if (depth == 1) {
            switch (k) {
                case TokenKind::DoubleHash:
                case TokenKind::Comma:
                case TokenKind::FirstMatchKeyword:
                case TokenKind::AndKeyword:
                case TokenKind::OrKeyword:
                case TokenKind::IntersectKeyword:
                case TokenKind::WithinKeyword:
                case TokenKind::ThroughoutKeyword:
                case TokenKind::At:
                    has_seq_op = true;
                    break;
                default:
                    break;
            }
        } else if (depth > 1) {
            if (k == TokenKind::DoubleHash || k == TokenKind::AndKeyword || k == TokenKind::OrKeyword ||
                k == TokenKind::IntersectKeyword || k == TokenKind::WithinKeyword ||
                k == TokenKind::ThroughoutKeyword || k == TokenKind::FirstMatchKeyword) {
                has_seq_op = true;
            }
        }
        ++i;
    }
}

PropertyExprSyntax* Parser::parse_property_prefix() {
    switch (base_.peek_kind()) {
        case TokenKind::OpenParenthesis:
            if (is_parenthesized_property_expr()) {
                Token op = base_.consume();
                auto* inner = parse_property_expr();
                auto* ml = parse_sequence_match_list();
                Token cp = base_.expect(TokenKind::CloseParenthesis);
                return make<ParenthesizedPropertyExprSyntax>(op, inner, ml, cp);
            }
            return make<SimplePropertyExprSyntax>(parse_sequence_expr());
        case TokenKind::At: {
            auto* clk = parse_event_control();
            return make<ClockingPropertyExprSyntax>(clk, parse_property_expr());
        }
        case TokenKind::StrongKeyword:
        case TokenKind::WeakKeyword: {
            Token kw = base_.consume();
            Token op = base_.expect(TokenKind::OpenParenthesis);
            auto* seq = parse_sequence_expr();
            Token cp = base_.expect(TokenKind::CloseParenthesis);
            return make<StrongWeakPropertyExprSyntax>(kw, op, seq, cp);
        }
        case TokenKind::NotKeyword: {
            Token kw = base_.consume();
            return make<UnaryPropertyExprSyntax>(kw, parse_property_expr());
        }
        case TokenKind::NextTimeKeyword:
        case TokenKind::SNextTimeKeyword:
        case TokenKind::AlwaysKeyword:
        case TokenKind::SAlwaysKeyword:
        case TokenKind::EventuallyKeyword:
        case TokenKind::SEventuallyKeyword: {
            Token op = base_.consume();
            if (base_.peek_kind() == TokenKind::OpenBracket) {
                Token ob = base_.consume();
                SelectorSyntax* sel = base_.peek_kind() == TokenKind::CloseBracket ? nullptr : parse_selector();
                Token cb = base_.expect(TokenKind::CloseBracket);
                return make<UnarySelectPropertyExprSyntax>(op, ob, sel, cb, parse_property_expr());
            }
            return make<UnaryPropertyExprSyntax>(op, parse_property_expr());
        }
        case TokenKind::AcceptOnKeyword:
        case TokenKind::RejectOnKeyword:
        case TokenKind::SyncAcceptOnKeyword:
        case TokenKind::SyncRejectOnKeyword: {
            Token kw = base_.consume();
            Token op = base_.expect(TokenKind::OpenParenthesis);
            auto* e = parse_expression();
            Token cp = base_.expect(TokenKind::CloseParenthesis);
            return make<AcceptOnPropertyExprSyntax>(kw, op, e, cp, parse_property_expr());
        }
        case TokenKind::IfKeyword: {
            Token if_kw = base_.consume();
            Token op = base_.expect(TokenKind::OpenParenthesis);
            auto* cond = parse_expression();
            Token cp = base_.expect(TokenKind::CloseParenthesis);
            auto* body = parse_property_expr();
            ElsePropertyClauseSyntax* els = nullptr;
            if (base_.peek_kind() == TokenKind::ElseKeyword) {
                Token ek = base_.consume();
                els = make<ElsePropertyClauseSyntax>(ek, parse_property_expr());
            }
            return make<ConditionalPropertyExprSyntax>(if_kw, op, cond, cp, body, els);
        }
        case TokenKind::CaseKeyword: {
            Token ckw = base_.consume();
            Token cop = base_.expect(TokenKind::OpenParenthesis);
            auto* cexpr = parse_expression();
            Token ccp = base_.expect(TokenKind::CloseParenthesis);
            std::vector<PropertyCaseItemSyntax*> items;
            while (!base_.is_at_end() && base_.peek_kind() != TokenKind::EndCaseKeyword) {
                auto before = base_.peek().location;
                if (base_.peek_kind() == TokenKind::DefaultKeyword) {
                    Token def = base_.consume();
                    Token col = base_.consume_if_or_empty(TokenKind::Colon);
                    auto* pe = parse_property_expr();
                    Token semi = base_.consume_if_or_empty(TokenKind::Semicolon);
                    items.push_back(make<DefaultPropertyCaseItemSyntax>(def, col, pe, semi));
                } else {
                    auto exprs = parse_expression_list(TokenKind::Colon);
                    Token col = base_.expect(TokenKind::Colon);
                    auto* pe = parse_property_expr();
                    Token semi = base_.expect(TokenKind::Semicolon);
                    items.push_back(make<StandardPropertyCaseItemSyntax>(exprs, col, pe, semi));
                }
                if (base_.peek().location == before) base_.skip_token();
            }
            return make<CasePropertyExprSyntax>(ckw, cop, cexpr, ccp, make_list(items),
                                                base_.expect(TokenKind::EndCaseKeyword));
        }
        default:
            return make<SimplePropertyExprSyntax>(parse_sequence_expr());
    }
}

SequenceExprSyntax* Parser::parse_sequence_expr() {
    return parse_sequence_sub_expr(0);
}

SequenceExprSyntax* Parser::parse_sequence_sub_expr(int min_prec) {
    auto* left = parse_sequence_delayed();
    while (true) {
        auto pk = base_.peek_kind();
        if ((pk == TokenKind::AndKeyword || pk == TokenKind::OrKeyword) && is_property_expr_start_at(1))
            break;
        auto bin_kind = SyntaxFacts::get_binary_sequence_expr(pk);
        if (bin_kind == SyntaxKind::Unknown) break;
        int prec = SyntaxFacts::get_precedence(bin_kind);
        if (prec == 0 || prec < min_prec) break;
        Token op = base_.consume();
        int next_prec = SyntaxFacts::is_right_associative(bin_kind) ? prec : prec + 1;
        auto* right = parse_sequence_sub_expr(next_prec);
        left = make<BinarySequenceExprSyntax>(bin_kind, left, op, right);
    }
    return left;
}

SequenceExprSyntax* Parser::parse_sequence_delayed() {
    if (base_.peek_kind() == TokenKind::DoubleHash) {
        std::vector<DelayedSequenceElementSyntax*> elems;
        while (base_.peek_kind() == TokenKind::DoubleHash)
            elems.push_back(parse_delayed_sequence_element());
        return make<DelayedSequenceExprSyntax>(nullptr, make_list(elems));
    }
    auto* first = parse_sequence_primary();
    if (base_.peek_kind() == TokenKind::DoubleHash) {
        std::vector<DelayedSequenceElementSyntax*> elems;
        while (base_.peek_kind() == TokenKind::DoubleHash)
            elems.push_back(parse_delayed_sequence_element());
        return make<DelayedSequenceExprSyntax>(first, make_list(elems));
    }
    return first;
}

DelayedSequenceElementSyntax* Parser::parse_delayed_sequence_element() {
    Token dh = base_.expect(TokenKind::DoubleHash);
    if (base_.peek_kind() == TokenKind::OpenBracket) {
        Token ob = base_.consume();
        Token op = (base_.peek_kind() == TokenKind::Star || base_.peek_kind() == TokenKind::Plus)
            ? base_.consume() : Token::empty();
        SelectorSyntax* rng = (op.is_empty() && base_.peek_kind() != TokenKind::CloseBracket)
            ? parse_selector() : nullptr;
        Token cb = base_.expect(TokenKind::CloseBracket);
        return make<DelayedSequenceElementSyntax>(dh, nullptr, ob, op, rng, cb, parse_sequence_primary());
    }
    auto* dv = parse_delay_value();
    return make<DelayedSequenceElementSyntax>(dh, dv, Token::empty(), Token::empty(), nullptr,
                                              Token::empty(), parse_sequence_primary());
}

SequenceExprSyntax* Parser::parse_sequence_primary() {
    switch (base_.peek_kind()) {
        case TokenKind::OpenParenthesis:
            if (is_parenthesized_event_expr(false)) {
                Token op = base_.consume();
                auto* ev = parse_event_expression();
                Token cp = base_.expect(TokenKind::CloseParenthesis);
                auto* ec = make<EventControlWithExpressionSyntax>(Token::empty(), make<ParenthesizedEventExpressionSyntax>(op, ev, cp));
                return make<ClockingSequenceExprSyntax>(ec, nullptr);
            }
            if (is_parenthesized_sequence_expr()) {
                Token op = base_.consume();
                auto* seq = parse_sequence_expr();
                auto* ml = parse_sequence_match_list();
                Token cp = base_.expect(TokenKind::CloseParenthesis);
                return make<ParenthesizedSequenceExprSyntax>(op, seq, ml, cp, parse_sequence_repetition());
            }
            {
                ExprOptions opts;
                opts.in_sequence = true;
                auto* e = parse_sub_expression(opts, 0);
                return make<SimpleSequenceExprSyntax>(e, parse_sequence_repetition());
            }
        case TokenKind::FirstMatchKeyword: {
            Token fm = base_.consume();
            Token op = base_.expect(TokenKind::OpenParenthesis);
            auto* seq = parse_sequence_expr();
            auto* ml = parse_sequence_match_list();
            Token cp = base_.expect(TokenKind::CloseParenthesis);
            return make<FirstMatchSequenceExprSyntax>(fm, op, seq, ml, cp);
        }
        case TokenKind::At: {
            auto* clk = parse_event_control();
            return make<ClockingSequenceExprSyntax>(clk, parse_sequence_primary());
        }
        case TokenKind::PosEdgeKeyword:
        case TokenKind::NegEdgeKeyword:
        case TokenKind::EdgeKeyword: {
            auto* ev = parse_event_expression_no_comma();
            auto* ec = make<EventControlWithExpressionSyntax>(Token::empty(), ev);
            return make<ClockingSequenceExprSyntax>(ec, nullptr);
        }
        default: {
            ExprOptions opts;
            opts.in_sequence = true;
            auto* e = parse_sub_expression(opts, 0);
            return make<SimpleSequenceExprSyntax>(e, parse_sequence_repetition());
        }
    }
}

SequenceMatchListSyntax* Parser::parse_sequence_match_list() {
    if (base_.peek_kind() != TokenKind::Comma) return nullptr;
    Token comma = base_.consume();
    std::vector<SyntaxElement<PropertyExprSyntax>> items;
    while (true) {
        auto* seq = make<SimpleSequenceExprSyntax>(parse_expression_or_assignment(), nullptr);
        items.emplace_back(make<SimplePropertyExprSyntax>(seq));
        if (auto c = base_.consume_if(TokenKind::Comma)) items.emplace_back(*c);
        else break;
    }
    return make<SequenceMatchListSyntax>(comma, make_sep_list(items));
}

SequenceRepetitionSyntax* Parser::parse_sequence_repetition() {
    if (base_.peek_kind() == TokenKind::OpenBracket) {
        auto k1 = base_.peek_kind_at(1);
        if (k1 == TokenKind::Star || k1 == TokenKind::Plus ||
            k1 == TokenKind::MinusArrow || k1 == TokenKind::Equals) {
            Token ob = base_.consume();
            Token op = base_.consume();
            SelectorSyntax* sel = base_.peek_kind() == TokenKind::CloseBracket ? nullptr : parse_selector();
            return make<SequenceRepetitionSyntax>(ob, op, sel, base_.expect(TokenKind::CloseBracket));
        }
    }
    return nullptr;
}

} // namespace vfe::parsing
