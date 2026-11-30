//! SystemVerilog expression, pattern, timing control, event, sequence, and property parser.
//! Ported from upstream slang::parsing::Parser (Parser_expressions.cpp).

use crate::diagnostics::DiagCode;
use crate::parsing::number_parser::NumberParser;
use crate::parsing::parser::{ExprOptions, NameOptions, Parser};
use crate::parsing::token::Token;
use crate::parsing::token_kind::TokenKind;
use crate::syntax::all_syntax::*;
use crate::syntax::syntax_facts::SyntaxFacts;
use crate::syntax::syntax_kind::SyntaxKind;
use crate::syntax::syntax_node::{SeparatedSyntaxList, SyntaxList, SyntaxNodeLike};

impl<'a> Parser<'a> {
    /// Parses a standard expression (without top-level min:typ:max or assignment).
    pub fn parse_expression(&mut self) -> SyntaxNode {
        self.parse_sub_expression(ExprOptions::default(), 0)
    }

    pub fn parse_expression_or_assignment(&mut self) -> SyntaxNode {
        let mut opts = ExprOptions::default();
        opts.allow_assignment = true;
        self.parse_sub_expression(opts, 0)
    }

    pub fn parse_min_typ_max_expression(&mut self) -> SyntaxNode {
        let mut opts = ExprOptions::default();
        opts.allow_min_typ_max = true;
        self.parse_sub_expression(opts, 0)
    }

    /// Precedence-climbing expression parser matching IEEE 1800-2017 Table 11-2 & slang.
    pub fn parse_sub_expression(&mut self, opts: ExprOptions, min_prec: u32) -> SyntaxNode {
        if !self.base.enter_recursion() {
            return LiteralExpressionSyntax {
                kind: SyntaxKind::IntegerLiteralExpression,
                literal: Token::new_missing(TokenKind::IntegerLiteral, self.base.peek().location()),
            }
            .into();
        }

        let mut left = self.parse_prefix_expression(opts);

        loop {
            let kind = self.base.peek_kind();

            // Min:Typ:Max expression (lowest precedence when enabled)
            if opts.allow_min_typ_max && min_prec == 0 && kind == TokenKind::Colon {
                let colon1 = self.base.consume();
                let mut inner_opts = opts;
                inner_opts.allow_min_typ_max = false;
                let typ = self.parse_sub_expression(inner_opts, 0);
                let colon2 = self.base.expect(TokenKind::Colon);
                let max = self.parse_sub_expression(inner_opts, 0);
                left = MinTypMaxExpressionSyntax {
                    min: Box::new(left),
                    colon1,
                    typ: Box::new(typ),
                    colon2,
                    max: Box::new(max),
                }
                .into();
                break;
            }

            // Conditional operator `cond ? true_expr : false_expr` (precedence 3, right-associative)
            if min_prec <= 3
                && (matches!(kind, TokenKind::Question | TokenKind::MatchesKeyword)
                    || (kind == TokenKind::TripleAnd && !opts.disallow_triple_and))
            {
                let cond_pred = self.parse_conditional_predicate_rest(left);
                if self.base.peek_kind() == TokenKind::Question {
                    let question = self.base.consume();
                    let attributes = self.parse_attributes();
                    let mut true_opts = opts;
                    true_opts.allow_min_typ_max = false;
                    let true_expr = self.parse_sub_expression(true_opts, 0);
                    let colon = self.base.expect(TokenKind::Colon);
                    let false_expr = self.parse_sub_expression(opts, 3);
                    left = ConditionalExpressionSyntax {
                        predicate: Box::new(cond_pred),
                        question,
                        attributes,
                        left: Box::new(true_expr),
                        colon,
                        right: Box::new(false_expr),
                    }
                    .into();
                    continue;
                } else {
                    // If `matches` or `&&&` without `?`, wrap back nicely
                    let first_cond = cond_pred.conditions.elements.into_iter().next();
                    left = match first_cond {
                        Some(crate::syntax::syntax_node::SyntaxElement::Node(cp)) => *cp.expr,
                        _ => BadExpressionSyntax {
                            expr: Box::new(
                                LiteralExpressionSyntax {
                                    kind: SyntaxKind::IntegerLiteralExpression,
                                    literal: Token::empty(),
                                }
                                .into(),
                            ),
                        }
                        .into(),
                    };
                    break;
                }
            }

            // `inside { range_list }`
            if kind == TokenKind::InsideKeyword {
                let prec = SyntaxFacts::get_precedence(SyntaxKind::InsideExpression);
                if prec < min_prec {
                    break;
                }
                let inside = self.base.consume();
                let ranges = self.parse_range_list();
                left = InsideExpressionSyntax {
                    expr: Box::new(left),
                    inside,
                    ranges: Box::new(ranges),
                }
                .into();
                continue;
            }

            // `dist { ... }`
            if kind == TokenKind::DistKeyword {
                let prec = SyntaxFacts::get_precedence(SyntaxKind::ExpressionOrDist);
                if prec < min_prec {
                    break;
                }
                let distribution = self.parse_dist_constraint_list();
                left = ExpressionOrDistSyntax {
                    expr: Box::new(left),
                    distribution: Box::new(distribution),
                }
                .into();
                continue;
            }

            // Do not treat `*)` (attribute close) as a binary multiply operator
            if kind == TokenKind::Star && self.base.peek_kind_at(1) == TokenKind::CloseParenthesis {
                break;
            }
            if opts.in_constraint && kind == TokenKind::MinusArrow {
                break;
            }

            // Nonblocking assignment `<=` when assignment is allowed (and not disallowed)
            let op_kind = if kind == TokenKind::LessThanEquals && opts.allow_assignment && min_prec <= 1 && !opts.disallow_less_than_equals {
                // In statement context (`a <= b` or `a <= #5 b`), distinguish from comparison:
                // When allow_assignment is true at top level, treat `<=` at prec <= 1 as NonblockingAssignment
                SyntaxKind::NonblockingAssignmentExpression
            } else {
                SyntaxFacts::get_binary_expression(kind)
            };

            if op_kind == SyntaxKind::Unknown {
                break;
            }

            if SyntaxFacts::is_assignment_operator(op_kind) && !opts.allow_assignment {
                break;
            }

            let prec = SyntaxFacts::get_precedence(op_kind);
            if prec == 0 || prec < min_prec {
                break;
            }

            let operator_token = self.base.consume();
            let attributes = self.parse_attributes();

            // RHS of assignment may have an intra-assignment timing control (`a = #5 b;`, `a <= @(posedge clk) b;`)
            let right = if SyntaxFacts::is_assignment_operator(op_kind)
                && SyntaxFacts::is_possible_delay_or_event_control(self.base.peek_kind())
            {
                let timing = self.parse_timing_control();
                let mut rhs_opts = opts;
                rhs_opts.allow_assignment = false;
                let expr = self.parse_sub_expression(rhs_opts, 0);
                TimingControlExpressionSyntax {
                    timing: Box::new(timing),
                    expr: Box::new(expr),
                }
                .into()
            } else {
                let next_prec = if SyntaxFacts::is_right_associative(op_kind)
                    || SyntaxFacts::is_assignment_operator(op_kind)
                {
                    prec
                } else {
                    prec + 1
                };
                let mut rhs_opts = opts;
                if SyntaxFacts::is_assignment_operator(op_kind) {
                    rhs_opts.allow_assignment = false;
                }
                self.parse_sub_expression(rhs_opts, next_prec)
            };

            left = BinaryExpressionSyntax {
                kind: op_kind,
                left: Box::new(left),
                operator_token,
                attributes,
                right: Box::new(right),
            }
            .into();
        }

        self.base.leave_recursion();
        left
    }

    fn parse_prefix_expression(&mut self, opts: ExprOptions) -> SyntaxNode {
        let kind = self.base.peek_kind();
        let unary_kind = SyntaxFacts::get_unary_prefix_expression(kind);
        if unary_kind != SyntaxKind::Unknown {
            let operator_token = self.base.consume();
            let attributes = self.parse_attributes();
            let prec = SyntaxFacts::get_precedence(unary_kind);
            let operand = self.parse_sub_expression(opts, prec);
            return PrefixUnaryExpressionSyntax {
                kind: unary_kind,
                operator_token,
                attributes,
                operand: Box::new(operand),
            }
            .into();
        }

        if kind == TokenKind::TaggedKeyword {
            let tagged = self.base.consume();
            let member = self.base.expect(TokenKind::Identifier);
            let expr = if SyntaxFacts::is_possible_expression(self.base.peek_kind())
                && !matches!(
                    self.base.peek_kind(),
                    TokenKind::Semicolon
                        | TokenKind::Comma
                        | TokenKind::CloseParenthesis
                        | TokenKind::CloseBrace
                        | TokenKind::CloseBracket
                        | TokenKind::Colon
                )
            {
                Some(Box::new(self.parse_sub_expression(opts, 15)))
            } else {
                None
            };
            return TaggedUnionExpressionSyntax {
                tagged,
                member,
                expr,
            }
            .into();
        }

        let primary = self.parse_primary_expression(opts);
        self.parse_postfix_expression(primary, opts)
    }

    fn parse_primary_expression(&mut self, opts: ExprOptions) -> SyntaxNode {
        let kind = self.base.peek_kind();

        // Check for sized vector literal: `8'hFF`, `32'sd10`, or unsized `'hFF`
        if kind == TokenKind::IntegerBase {
            return self.parse_integer_vector_literal(Token::empty());
        }
        if kind == TokenKind::IntegerLiteral {
            if self.base.peek_kind_at(1) == TokenKind::IntegerBase {
                let size = self.base.consume();
                return self.parse_integer_vector_literal(size);
            }
            // Check for size cast `8'(expr)` or assignment pattern `8'{...}`
            if self.base.peek_kind_at(1) == TokenKind::ApostropheOpenBrace {
                let lit = self.base.consume();
                let lit_node: SyntaxNode = LiteralExpressionSyntax {
                    kind: SyntaxKind::IntegerLiteralExpression,
                    literal: lit,
                }
                .into();
                let pattern = self.parse_assignment_pattern();
                return AssignmentPatternExpressionSyntax {
                    type_: Some(Box::new(lit_node)),
                    pattern: Box::new(pattern),
                }
                .into();
            }
            let literal = self.base.consume();
            return LiteralExpressionSyntax {
                kind: SyntaxKind::IntegerLiteralExpression,
                literal,
            }
            .into();
        }

        // Other literals: string, real, time, unbased-unsized ('0, '1, 'x, 'z), null, $
        let lit_kind = SyntaxFacts::get_literal_expression(kind);
        if lit_kind != SyntaxKind::Unknown {
            let literal = self.base.consume();
            return LiteralExpressionSyntax {
                kind: lit_kind,
                literal,
            }
            .into();
        }

        match kind {
            TokenKind::OpenParenthesis => {
                let open_paren = self.base.consume();
                let mut inner_opts = ExprOptions::default();
                inner_opts.allow_min_typ_max = true;
                inner_opts.allow_assignment = true;
                inner_opts.disallow_less_than_equals = true;
                let expression = self.parse_sub_expression(inner_opts, 0);
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                ParenthesizedExpressionSyntax {
                    open_paren,
                    expression: Box::new(expression),
                    close_paren,
                }
                .into()
            }
            TokenKind::OpenBrace => self.parse_concatenation_or_streaming(),
            TokenKind::ApostropheOpenBrace => {
                let pattern = self.parse_assignment_pattern();
                AssignmentPatternExpressionSyntax {
                    type_: None,
                    pattern: Box::new(pattern),
                }
                .into()
            }
            TokenKind::SignedKeyword | TokenKind::UnsignedKeyword | TokenKind::ConstKeyword
                if self.base.peek_kind_at(1) == TokenKind::Apostrophe =>
            {
                let signing = self.base.consume();
                let apostrophe = self.base.consume();
                let inner = self.parse_parenthesized_expression();
                SignedCastExpressionSyntax {
                    signing,
                    apostrophe,
                    inner: Box::new(inner),
                }
                .into()
            }
            TokenKind::NewKeyword => self.parse_new_expression(None),
            TokenKind::TypeKeyword => {
                let tr = self.parse_type_reference();
                if self.base.peek_kind() == TokenKind::ApostropheOpenBrace {
                    let pattern = self.parse_assignment_pattern();
                    return AssignmentPatternExpressionSyntax {
                        type_: Some(Box::new(tr)),
                        pattern: Box::new(pattern),
                    }
                    .into();
                }
                tr
            }
            TokenKind::DefaultKeyword => {
                // `default` can appear as a key in structured assignment patterns `'{default: 0}`
                let literal = self.base.consume();
                LiteralExpressionSyntax {
                    kind: SyntaxKind::DefaultPatternKeyExpression,
                    literal,
                }
                .into()
            }
            TokenKind::Identifier
            | TokenKind::SystemIdentifier
            | TokenKind::UnitSystemName
            | TokenKind::RootSystemName
            | TokenKind::LocalKeyword
            | TokenKind::ThisKeyword
            | TokenKind::SuperKeyword => {
                let name = self.parse_name_with_options(NameOptions::ExpectingExpression);
                // Check for `super.new(...)` or `pkg::cls::new(...)`
                if name.kind() == SyntaxKind::ScopedName {
                    if let SyntaxNode::ScopedName(ref sn) = name {
                        if sn.right.kind() == SyntaxKind::ConstructorName {
                            return self.parse_new_expression(Some(name));
                        }
                    }
                }
                // Check for typed assignment pattern `my_type_t'{...}`
                if self.base.peek_kind() == TokenKind::ApostropheOpenBrace {
                    let named_type: SyntaxNode = NamedTypeSyntax {
                        name: Box::new(name),
                    }
                    .into();
                    let pattern = self.parse_assignment_pattern();
                    return AssignmentPatternExpressionSyntax {
                        type_: Some(Box::new(named_type)),
                        pattern: Box::new(pattern),
                    }
                    .into();
                }
                name
            }
            _ if SyntaxFacts::get_integer_type(kind) != SyntaxKind::Unknown
                || SyntaxFacts::get_keyword_type(kind) != SyntaxKind::Unknown
                || matches!(
                    kind,
                    TokenKind::StructKeyword | TokenKind::UnionKeyword | TokenKind::EnumKeyword
                ) =>
            {
                let dt = self.parse_data_type(false);
                if self.base.peek_kind() == TokenKind::ApostropheOpenBrace {
                    let pattern = self.parse_assignment_pattern();
                    return AssignmentPatternExpressionSyntax {
                        type_: Some(Box::new(dt)),
                        pattern: Box::new(pattern),
                    }
                    .into();
                }
                dt
            }
            _ => {
                let loc = self.base.peek().location();
                self.base.add_diag(DiagCode::ExpectedExpression, loc);
                let _ = opts;
                LiteralExpressionSyntax {
                    kind: SyntaxKind::IntegerLiteralExpression,
                    literal: Token::new_missing(TokenKind::IntegerLiteral, loc),
                }
                .into()
            }
        }
    }

    fn parse_postfix_expression(&mut self, mut expr: SyntaxNode, opts: ExprOptions) -> SyntaxNode {
        loop {
            match self.base.peek_kind() {
                TokenKind::OpenBracket => {
                    let k1 = self.base.peek_kind_at(1);
                    if matches!(k1, TokenKind::Star | TokenKind::MinusArrow | TokenKind::Equals) {
                        break;
                    }
                    if opts.in_sequence
                        && k1 == TokenKind::Plus
                        && self.base.peek_kind_at(2) == TokenKind::CloseBracket
                    {
                        break;
                    }
                    let select = self.parse_element_select();
                    expr = ElementSelectExpressionSyntax {
                        left: Box::new(expr),
                        select: Box::new(select),
                    }
                    .into();
                }
                TokenKind::Dot => {
                    let dot = self.base.consume();
                    let name = if self.base.peek_kind() == TokenKind::NewKeyword {
                        // `super.new(...)`
                        let new_kw = self.base.consume();
                        let scoped: SyntaxNode = ScopedNameSyntax {
                            left: Box::new(expr),
                            separator: dot,
                            right: Box::new(
                                KeywordNameSyntax {
                                    kind: SyntaxKind::ConstructorName,
                                    keyword: new_kw,
                                }
                                .into(),
                            ),
                        }
                        .into();
                        return self.parse_new_expression(Some(scoped));
                    } else if SyntaxFacts::get_keyword_name_expression(self.base.peek_kind())
                        != SyntaxKind::Unknown
                    {
                        self.base.consume()
                    } else {
                        self.base.expect(TokenKind::Identifier)
                    };
                    expr = MemberAccessExpressionSyntax {
                        left: Box::new(expr),
                        dot,
                        name,
                    }
                    .into();
                }
                TokenKind::OpenParenthesis => {
                    // Check if `(* attr *)` attribute on invocation vs argument list
                    if self.base.peek_kind_at(1) == TokenKind::Star {
                        let attributes = self.parse_attributes();
                        let arguments = if self.base.peek_kind() == TokenKind::OpenParenthesis {
                            Some(Box::new(self.parse_argument_list()))
                        } else {
                            None
                        };
                        expr = InvocationExpressionSyntax {
                            left: Box::new(expr),
                            attributes,
                            arguments,
                        }
                        .into();
                    } else {
                        let arguments = self.parse_argument_list();
                        expr = InvocationExpressionSyntax {
                            left: Box::new(expr),
                            attributes: SyntaxList::empty(),
                            arguments: Some(Box::new(arguments)),
                        }
                        .into();
                    }
                }
                TokenKind::Apostrophe => {
                    let apostrophe = self.base.consume();
                    let right = self.parse_parenthesized_expression();
                    expr = CastExpressionSyntax {
                        left: Box::new(expr),
                        apostrophe,
                        right: Box::new(right),
                    }
                    .into();
                }
                TokenKind::WithKeyword
                    if matches!(
                        self.base.peek_kind_at(1),
                        TokenKind::OpenParenthesis | TokenKind::OpenBrace | TokenKind::OpenBracket
                    ) =>
                {
                    let with = self.base.consume();
                    let args = if self.base.peek_kind() == TokenKind::OpenParenthesis {
                        let open_paren = self.base.consume();
                        let expressions = self.parse_expression_list(TokenKind::CloseParenthesis);
                        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                        Some(Box::new(ParenExpressionListSyntax {
                            open_paren,
                            expressions,
                            close_paren,
                        }))
                    } else {
                        None
                    };
                    let constraints = if self.base.peek_kind() == TokenKind::OpenBrace {
                        Some(Box::new(self.parse_constraint_block()))
                    } else if self.base.peek_kind() == TokenKind::OpenBracket {
                        // `arr.find with (item > 0)` uses parens above; handle `[...]` gracefully
                        None
                    } else {
                        None
                    };
                    expr = ArrayOrRandomizeMethodExpressionSyntax {
                        method: Box::new(expr),
                        with,
                        args,
                        constraints,
                    }
                    .into();
                }
                TokenKind::DoublePlus | TokenKind::DoubleMinus => {
                    let post_kind = SyntaxFacts::get_unary_postfix_expression(self.base.peek_kind());
                    let operator_token = self.base.consume();
                    expr = PostfixUnaryExpressionSyntax {
                        kind: post_kind,
                        operand: Box::new(expr),
                        attributes: SyntaxList::empty(),
                        operator_token,
                    }
                    .into();
                }
                _ => break,
            }
        }
        expr
    }

    fn parse_integer_vector_literal(&mut self, size: Token) -> SyntaxNode {
        let base = self.base.expect(TokenKind::IntegerBase);
        let lang = self.options.language_version;

        let mut digit_tokens = Vec::new();
        while SyntaxFacts::is_possible_vector_digit(self.base.peek_kind()) {
            let tok = self.base.consume();
            let split = {
                let mut np = NumberParser::new(self.base.diagnostics_mut(), lang);
                np.start_vector(&base, if size.is_empty() { None } else { Some(&size) });
                // Quick check on just this token for hex `1e+2` split
                if base.numeric_flags.base == Some(crate::parsing::token::LiteralBase::Hex)
                    && tok.kind == TokenKind::RealLiteral
                {
                    tok.raw_text().find(['+', '-'])
                } else {
                    None
                }
            };
            if let Some(split_off) = split {
                let prefix = Token::new(
                    TokenKind::Identifier,
                    tok.raw_text()[..split_off].to_string(),
                    tok.location(),
                    tok.trivia().to_vec(),
                );
                self.base.split_and_push_trailing(&tok, split_off);
                digit_tokens.push(prefix);
                break;
            }
            digit_tokens.push(tok);
            // Only glue adjacent tokens with NO whitespace between them
            if !self.base.peek().trivia().is_empty() {
                break;
            }
        }

        let value = if digit_tokens.is_empty() {
            let loc = base.range().end();
            self.base.add_diag(DiagCode::ExpectedVectorDigits, loc);
            Token::new_missing(TokenKind::IntegerLiteral, loc)
        } else {
            let mut np = NumberParser::new(self.base.diagnostics_mut(), lang);
            np.start_vector(&base, if size.is_empty() { None } else { Some(&size) });
            for (i, dt) in digit_tokens.iter().enumerate() {
                let _ = np.append(dt, i == 0);
            }
            np.finish_value(&digit_tokens[0], digit_tokens.len() == 1)
        };

        IntegerVectorExpressionSyntax { size, base, value }.into()
    }

    fn parse_concatenation_or_streaming(&mut self) -> SyntaxNode {
        let open_brace = self.base.expect(TokenKind::OpenBrace);

        // Empty queue literal `{}`
        if self.base.peek_kind() == TokenKind::CloseBrace {
            let close_brace = self.base.consume();
            return EmptyQueueExpressionSyntax {
                open_brace,
                close_brace,
            }
            .into();
        }

        // Streaming concatenation: `{<< [slice_size] { ... }}` or `{>> [slice_size] { ... }}`
        if matches!(
            self.base.peek_kind(),
            TokenKind::LeftShift | TokenKind::RightShift
        ) {
            let operator_token = self.base.consume();
            let slice_size = if self.base.peek_kind() != TokenKind::OpenBrace {
                if self.is_streaming_slice_type() {
                    Some(Box::new(self.parse_data_type(false)))
                } else {
                    Some(Box::new(self.parse_expression()))
                }
            } else {
                None
            };
            let inner_open_brace = self.base.expect(TokenKind::OpenBrace);
            let mut expressions = SeparatedSyntaxList::empty();
            while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseBrace {
                let expr = self.parse_expression();
                let with_range = if self.base.peek_kind() == TokenKind::WithKeyword {
                    let with_keyword = self.base.consume();
                    let range = self.parse_element_select();
                    Some(Box::new(StreamExpressionWithRangeSyntax {
                        with_keyword,
                        range: Box::new(range),
                    }))
                } else {
                    None
                };
                expressions.push_node(StreamExpressionSyntax {
                    expression: Box::new(expr),
                    with_range,
                });
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    expressions.push_token(comma);
                } else {
                    break;
                }
            }
            let inner_close_brace = self.base.expect(TokenKind::CloseBrace);
            let close_brace = self.base.expect(TokenKind::CloseBrace);
            return StreamingConcatenationExpressionSyntax {
                open_brace,
                operator_token,
                slice_size,
                inner_open_brace,
                expressions,
                inner_close_brace,
                close_brace,
            }
            .into();
        }

        let first = self.parse_expression();

        // Replication: `{count {a, b}}`
        if self.base.peek_kind() == TokenKind::OpenBrace {
            let inner_open = self.base.consume();
            let expressions = self.parse_expression_list(TokenKind::CloseBrace);
            let inner_close = self.base.expect(TokenKind::CloseBrace);
            let concat = ConcatenationExpressionSyntax {
                open_brace: inner_open,
                expressions,
                close_brace: inner_close,
            };
            let close_brace = self.base.expect(TokenKind::CloseBrace);
            return MultipleConcatenationExpressionSyntax {
                open_brace,
                expression: Box::new(first),
                concatenation: Box::new(concat),
                close_brace,
            }
            .into();
        }

        let mut expressions = SeparatedSyntaxList::empty();
        expressions.push_node(first);
        while let Some(comma) = self.base.consume_if(TokenKind::Comma) {
            expressions.push_token(comma);
            if self.base.peek_kind() == TokenKind::CloseBrace {
                break;
            }
            expressions.push_node(self.parse_expression());
        }
        let close_brace = self.base.expect(TokenKind::CloseBrace);
        ConcatenationExpressionSyntax {
            open_brace,
            expressions,
            close_brace,
        }
        .into()
    }

    fn is_streaming_slice_type(&mut self) -> bool {
        let k = self.base.peek_kind();
        SyntaxFacts::get_integer_type(k) != SyntaxKind::Unknown
            || SyntaxFacts::get_keyword_type(k) != SyntaxKind::Unknown
    }

    pub fn parse_assignment_pattern(&mut self) -> SyntaxNode {
        let open_brace = self.base.expect(TokenKind::ApostropheOpenBrace);
        if self.base.peek_kind() == TokenKind::CloseBrace {
            let close_brace = self.base.consume();
            return SimpleAssignmentPatternSyntax {
                open_brace,
                items: SeparatedSyntaxList::empty(),
                close_brace,
            }
            .into();
        }

        let first = self.parse_expression();

        // Replicated assignment pattern: `'{N{a, b}}`
        if self.base.peek_kind() == TokenKind::OpenBrace {
            let inner_open_brace = self.base.consume();
            let items = self.parse_expression_list(TokenKind::CloseBrace);
            let inner_close_brace = self.base.expect(TokenKind::CloseBrace);
            let close_brace = self.base.expect(TokenKind::CloseBrace);
            return ReplicatedAssignmentPatternSyntax {
                open_brace,
                count_expr: Box::new(first),
                inner_open_brace,
                items,
                inner_close_brace,
                close_brace,
            }
            .into();
        }

        // Structured assignment pattern: `'{key: val, default: 0}`
        if self.base.peek_kind() == TokenKind::Colon {
            let colon = self.base.consume();
            let val = self.parse_expression();
            let mut items = SeparatedSyntaxList::empty();
            items.push_node(AssignmentPatternItemSyntax {
                key: Box::new(first),
                colon,
                expr: Box::new(val),
            });
            while let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                items.push_token(comma);
                if self.base.peek_kind() == TokenKind::CloseBrace {
                    break;
                }
                let k = self.parse_expression();
                let c = self.base.expect(TokenKind::Colon);
                let v = self.parse_expression();
                items.push_node(AssignmentPatternItemSyntax {
                    key: Box::new(k),
                    colon: c,
                    expr: Box::new(v),
                });
            }
            let close_brace = self.base.expect(TokenKind::CloseBrace);
            return StructuredAssignmentPatternSyntax {
                open_brace,
                items,
                close_brace,
            }
            .into();
        }

        // Simple positional assignment pattern: `'{a, b, c}`
        let mut items = SeparatedSyntaxList::empty();
        items.push_node(first);
        while let Some(comma) = self.base.consume_if(TokenKind::Comma) {
            items.push_token(comma);
            if self.base.peek_kind() == TokenKind::CloseBrace {
                break;
            }
            items.push_node(self.parse_expression());
        }
        let close_brace = self.base.expect(TokenKind::CloseBrace);
        SimpleAssignmentPatternSyntax {
            open_brace,
            items,
            close_brace,
        }
        .into()
    }

    fn parse_new_expression(&mut self, scoped: Option<SyntaxNode>) -> SyntaxNode {
        let new_name = scoped.unwrap_or_else(|| {
            let keyword = self.base.expect(TokenKind::NewKeyword);
            KeywordNameSyntax {
                kind: SyntaxKind::ConstructorName,
                keyword,
            }
            .into()
        });

        match self.base.peek_kind() {
            TokenKind::OpenBracket => {
                let open_bracket = self.base.consume();
                let size_expr = self.parse_expression();
                let close_bracket = self.base.expect(TokenKind::CloseBracket);
                let initializer = if self.base.peek_kind() == TokenKind::OpenParenthesis {
                    Some(Box::new(self.parse_parenthesized_expression()))
                } else {
                    None
                };
                NewArrayExpressionSyntax {
                    new_keyword: Box::new(new_name),
                    open_bracket,
                    size_expr: Box::new(size_expr),
                    close_bracket,
                    initializer,
                }
                .into()
            }
            TokenKind::OpenParenthesis => {
                if self.base.peek_kind_at(1) == TokenKind::DefaultKeyword
                    && self.base.peek_kind_at(2) == TokenKind::CloseParenthesis
                {
                    let open_paren = self.base.consume();
                    let default_keyword = self.base.consume();
                    let close_paren = self.base.consume();
                    return SuperNewDefaultedArgsExpressionSyntax {
                        scoped_new: Box::new(new_name),
                        open_paren,
                        default_keyword,
                        close_paren,
                    }
                    .into();
                }
                let arg_list = self.parse_argument_list();
                NewClassExpressionSyntax {
                    scoped_new: Box::new(new_name),
                    arg_list: Some(Box::new(arg_list)),
                }
                .into()
            }
            k if SyntaxFacts::is_possible_expression(k)
                && !matches!(
                    k,
                    TokenKind::Semicolon
                        | TokenKind::Comma
                        | TokenKind::CloseParenthesis
                        | TokenKind::CloseBrace
                        | TokenKind::CloseBracket
                        | TokenKind::Colon
                ) =>
            {
                let expr = self.parse_expression();
                CopyClassExpressionSyntax {
                    scoped_new: Box::new(new_name),
                    expr: Box::new(expr),
                }
                .into()
            }
            _ => NewClassExpressionSyntax {
                scoped_new: Box::new(new_name),
                arg_list: None,
            }
            .into(),
        }
    }

    pub fn parse_parenthesized_expression(&mut self) -> ParenthesizedExpressionSyntax {
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let expression = self.parse_expression();
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        ParenthesizedExpressionSyntax {
            open_paren,
            expression: Box::new(expression),
            close_paren,
        }
    }

    pub fn parse_argument_list(&mut self) -> ArgumentListSyntax {
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let mut parameters = SeparatedSyntaxList::empty();
        if self.base.peek_kind() != TokenKind::CloseParenthesis {
            loop {
                let kind = self.base.peek_kind();
                if kind == TokenKind::CloseParenthesis || kind == TokenKind::EndOfFile {
                    break;
                }
                if kind == TokenKind::Comma {
                    parameters.push_node(
                        EmptyArgumentSyntax {
                            placeholder: Token::empty(),
                        }
                        .into(),
                    );
                    parameters.push_token(self.base.consume());
                    if self.base.peek_kind() == TokenKind::CloseParenthesis {
                        parameters.push_node(
                            EmptyArgumentSyntax {
                                placeholder: Token::empty(),
                            }
                            .into(),
                        );
                        break;
                    }
                    continue;
                }
                if kind == TokenKind::Dot {
                    let dot = self.base.consume();
                    let name = self.base.expect(TokenKind::Identifier);
                    let open_p = self.base.expect(TokenKind::OpenParenthesis);
                    let expr = if self.base.peek_kind() == TokenKind::CloseParenthesis {
                        None
                    } else {
                        Some(Box::new(self.parse_property_expr()))
                    };
                    let close_p = self.base.expect(TokenKind::CloseParenthesis);
                    parameters.push_node(
                        NamedArgumentSyntax {
                            dot,
                            name,
                            open_paren: open_p,
                            expr,
                            close_paren: close_p,
                        }
                        .into(),
                    );
                } else if self.base.peek_kind() == TokenKind::DefaultKeyword {
                    let id: SyntaxNode = KeywordNameSyntax {
                        kind: SyntaxKind::IdentifierName,
                        keyword: self.base.consume(),
                    }
                    .into();
                    let seq: SyntaxNode = SimpleSequenceExprSyntax {
                        expr: Box::new(id),
                        repetition: None,
                    }
                    .into();
                    let prop: SyntaxNode = SimplePropertyExprSyntax {
                        expr: Box::new(seq),
                    }
                    .into();
                    parameters.push_node(
                        OrderedArgumentSyntax {
                            expr: Box::new(prop),
                        }
                        .into(),
                    );
                } else if matches!(
                    self.base.peek_kind(),
                    TokenKind::PosEdgeKeyword | TokenKind::NegEdgeKeyword | TokenKind::EdgeKeyword
                ) {
                    let ev = self.parse_event_expression_no_comma();
                    let ec: SyntaxNode = EventControlWithExpressionSyntax {
                        at: Token::empty(),
                        expr: Box::new(ev),
                    }
                    .into();
                    let prop: SyntaxNode = ClockingPropertyExprSyntax {
                        event: Box::new(ec),
                        expr: None,
                    }
                    .into();
                    parameters.push_node(
                        OrderedArgumentSyntax {
                            expr: Box::new(prop),
                        }
                        .into(),
                    );
                } else if self.base.peek_kind() == TokenKind::At
                    && matches!(
                        self.base.peek_kind_at(1),
                        TokenKind::OpenParenthesis
                            | TokenKind::Identifier
                            | TokenKind::SystemIdentifier
                    )
                {
                    // Distinguish `@(posedge clk)` standalone event arg (followed by `,` or `)`)
                    // from `@(posedge clk) prop_expr` clocking property arg.
                    let clk = self.parse_event_control();
                    let prop_inner = if matches!(
                        self.base.peek_kind(),
                        TokenKind::Comma | TokenKind::CloseParenthesis
                    ) {
                        None
                    } else {
                        Some(Box::new(self.parse_property_expr()))
                    };
                    let prop: SyntaxNode = ClockingPropertyExprSyntax {
                        event: Box::new(clk),
                        expr: prop_inner,
                    }
                    .into();
                    parameters.push_node(
                        OrderedArgumentSyntax {
                            expr: Box::new(prop),
                        }
                        .into(),
                    );
                } else {
                    let expr = self.parse_property_expr();
                    parameters.push_node(
                        OrderedArgumentSyntax {
                            expr: Box::new(expr),
                        }
                        .into(),
                    );
                }

                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    parameters.push_token(comma);
                    if self.base.peek_kind() == TokenKind::CloseParenthesis {
                        parameters.push_node(
                            EmptyArgumentSyntax {
                                placeholder: Token::empty(),
                            }
                            .into(),
                        );
                        break;
                    }
                } else {
                    break;
                }
            }
        }
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        ArgumentListSyntax {
            open_paren,
            parameters,
            close_paren,
        }
    }

    pub fn parse_expression_list(&mut self, end_kind: TokenKind) -> SeparatedSyntaxList<SyntaxNode> {
        let mut list = SeparatedSyntaxList::empty();
        if self.base.peek_kind() == end_kind {
            return list;
        }
        loop {
            if self.base.is_at_end() || self.base.peek_kind() == end_kind {
                break;
            }
            list.push_node(self.parse_expression());
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                list.push_token(comma);
            } else {
                break;
            }
        }
        list
    }

    // --- Value Ranges & Range Lists (`inside`, `dist`, `coverpoint bins`) ---

    pub fn parse_range_list(&mut self) -> RangeListSyntax {
        let open_brace = self.base.expect(TokenKind::OpenBrace);
        let mut value_ranges = SeparatedSyntaxList::empty();
        if self.base.peek_kind() != TokenKind::CloseBrace {
            loop {
                if self.base.is_at_end() || self.base.peek_kind() == TokenKind::CloseBrace {
                    break;
                }
                value_ranges.push_node(self.parse_value_range_element());
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    value_ranges.push_token(comma);
                } else {
                    break;
                }
            }
        }
        let close_brace = self.base.expect(TokenKind::CloseBrace);
        RangeListSyntax {
            open_brace,
            value_ranges,
            close_brace,
        }
    }

    pub fn parse_value_range_element(&mut self) -> SyntaxNode {
        if self.base.peek_kind() == TokenKind::OpenBracket {
            let open_bracket = self.base.consume();
            let left = self.parse_expression();
            let op = match self.base.peek_kind() {
                TokenKind::Colon | TokenKind::PlusDivMinus | TokenKind::PlusModMinus => {
                    self.base.consume()
                }
                _ => self.base.expect(TokenKind::Colon),
            };
            let right = self.parse_expression();
            let close_bracket = self.base.expect(TokenKind::CloseBracket);
            ValueRangeExpressionSyntax {
                open_bracket,
                left: Box::new(left),
                op,
                right: Box::new(right),
                close_bracket,
            }
            .into()
        } else {
            self.parse_expression()
        }
    }

    pub fn parse_dist_constraint_list(&mut self) -> DistConstraintListSyntax {
        let dist = self.base.expect(TokenKind::DistKeyword);
        let open_brace = self.base.expect(TokenKind::OpenBrace);
        let mut items = SeparatedSyntaxList::empty();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseBrace {
            if self.base.peek_kind() == TokenKind::DefaultKeyword {
                let default_keyword = self.base.consume();
                let weight = self.parse_dist_weight();
                items.push_node(
                    DefaultDistItemSyntax {
                        default_keyword,
                        weight,
                    }
                    .into(),
                );
            } else {
                let range = self.parse_value_range_element();
                let weight = self.parse_dist_weight();
                items.push_node(
                    DistItemSyntax {
                        range: Box::new(range),
                        weight,
                    }
                    .into(),
                );
            }
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                items.push_token(comma);
            } else {
                break;
            }
        }
        let close_brace = self.base.expect(TokenKind::CloseBrace);
        DistConstraintListSyntax {
            dist,
            open_brace,
            items,
            close_brace,
        }
    }

    fn parse_dist_weight(&mut self) -> Option<Box<DistWeightSyntax>> {
        if matches!(
            self.base.peek_kind(),
            TokenKind::ColonEquals | TokenKind::ColonSlash
        ) {
            let op = self.base.consume();
            let expr = self.parse_expression();
            Some(Box::new(DistWeightSyntax {
                op,
                extra_op: Token::empty(),
                expr: Box::new(expr),
            }))
        } else {
            None
        }
    }

    // --- Conditional Predicates & Patterns ---

    pub fn parse_conditional_predicate(&mut self) -> ConditionalPredicateSyntax {
        let first_expr = self.parse_sub_expression(ExprOptions::default(), 4);
        let pred = self.parse_conditional_predicate_rest(first_expr);
        if self.base.peek_kind() == TokenKind::Question {
            let question = self.base.consume();
            let attributes = self.parse_attributes();
            let mut true_opts = ExprOptions::default();
            true_opts.allow_min_typ_max = false;
            let true_expr = self.parse_sub_expression(true_opts, 0);
            let colon = self.base.expect(TokenKind::Colon);
            let false_expr = self.parse_sub_expression(ExprOptions::default(), 3);
            let cond_expr: SyntaxNode = ConditionalExpressionSyntax {
                predicate: Box::new(pred),
                question,
                attributes,
                left: Box::new(true_expr),
                colon,
                right: Box::new(false_expr),
            }
            .into();
            return self.parse_conditional_predicate_rest(cond_expr);
        }
        pred
    }

    fn parse_conditional_predicate_rest(&mut self, first_expr: SyntaxNode) -> ConditionalPredicateSyntax {
        let mut conditions = SeparatedSyntaxList::empty();
        let first_matches = self.parse_matches_clause();
        conditions.push_node(ConditionalPatternSyntax {
            expr: Box::new(first_expr),
            matches_clause: first_matches,
        });
        while let Some(amp) = self.base.consume_if(TokenKind::TripleAnd) {
            conditions.push_token(amp);
            let expr = self.parse_sub_expression(ExprOptions::default(), 4);
            let matches_clause = self.parse_matches_clause();
            conditions.push_node(ConditionalPatternSyntax {
                expr: Box::new(expr),
                matches_clause,
            });
        }
        ConditionalPredicateSyntax { conditions }
    }

    pub fn parse_matches_clause(&mut self) -> Option<Box<MatchesClauseSyntax>> {
        if self.base.peek_kind() == TokenKind::MatchesKeyword {
            let matches_keyword = self.base.consume();
            let pattern = self.parse_pattern();
            Some(Box::new(MatchesClauseSyntax {
                matches_keyword,
                pattern: Box::new(pattern),
            }))
        } else {
            None
        }
    }

    pub fn parse_pattern(&mut self) -> SyntaxNode {
        match self.base.peek_kind() {
            TokenKind::Dot => {
                let dot = self.base.consume();
                if self.base.peek_kind() == TokenKind::Star {
                    let star = self.base.consume();
                    WildcardPatternSyntax { dot, star }.into()
                } else {
                    let variable_name = self.base.expect(TokenKind::Identifier);
                    VariablePatternSyntax { dot, variable_name }.into()
                }
            }
            TokenKind::TaggedKeyword => {
                let tagged = self.base.consume();
                let member_name = self.base.expect(TokenKind::Identifier);
                let pattern = if SyntaxFacts::is_possible_pattern(self.base.peek_kind())
                    && !matches!(
                        self.base.peek_kind(),
                        TokenKind::Colon
                            | TokenKind::Comma
                            | TokenKind::CloseParenthesis
                            | TokenKind::CloseBrace
                            | TokenKind::Question
                            | TokenKind::TripleAnd
                    )
                {
                    Some(Box::new(self.parse_pattern()))
                } else {
                    None
                };
                TaggedPatternSyntax {
                    tagged,
                    member_name,
                    pattern,
                }
                .into()
            }
            TokenKind::ApostropheOpenBrace => {
                let open_brace = self.base.consume();
                let mut members = SeparatedSyntaxList::empty();
                while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseBrace {
                    if self.base.peek_kind() == TokenKind::Identifier
                        && self.base.peek_kind_at(1) == TokenKind::Colon
                    {
                        let name = self.base.consume();
                        let colon = self.base.consume();
                        let pattern = self.parse_pattern();
                        members.push_node(
                            NamedStructurePatternMemberSyntax {
                                name,
                                colon,
                                pattern: Box::new(pattern),
                            }
                            .into(),
                        );
                    } else {
                        let pattern = self.parse_pattern();
                        members.push_node(
                            OrderedStructurePatternMemberSyntax {
                                pattern: Box::new(pattern),
                            }
                            .into(),
                        );
                    }
                    if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                        members.push_token(comma);
                    } else {
                        break;
                    }
                }
                let close_brace = self.base.expect(TokenKind::CloseBrace);
                StructurePatternSyntax {
                    open_brace,
                    members,
                    close_brace,
                }
                .into()
            }
            TokenKind::OpenParenthesis => {
                let open_paren = self.base.consume();
                let pattern = self.parse_pattern();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                ParenthesizedPatternSyntax {
                    open_paren,
                    pattern: Box::new(pattern),
                    close_paren,
                }
                .into()
            }
            _ => {
                let expr = self.parse_sub_expression(ExprOptions::default(), 4);
                ExpressionPatternSyntax {
                    expr: Box::new(expr),
                }
                .into()
            }
        }
    }

    // --- Timing Controls & Event Expressions ---

    pub fn parse_timing_control(&mut self) -> SyntaxNode {
        match self.base.peek_kind() {
            TokenKind::Hash => {
                let hash = self.base.consume();
                if self.base.peek_kind() == TokenKind::OneStep {
                    let one_step = self.base.consume();
                    return OneStepDelaySyntax { hash, one_step }.into();
                }
                let delay_value = self.parse_delay_value();
                DelaySyntax {
                    kind: SyntaxKind::DelayControl,
                    hash,
                    delay_value: Box::new(delay_value),
                }
                .into()
            }
            TokenKind::DoubleHash => {
                let hash = self.base.consume();
                let delay_value = self.parse_delay_value();
                DelaySyntax {
                    kind: SyntaxKind::CycleDelay,
                    hash,
                    delay_value: Box::new(delay_value),
                }
                .into()
            }
            TokenKind::At => self.parse_event_control(),
            TokenKind::RepeatKeyword => {
                let repeat = self.base.consume();
                let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                let expr = self.parse_expression();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                let event_control = if self.base.peek_kind() == TokenKind::At {
                    Some(Box::new(self.parse_event_control()))
                } else {
                    None
                };
                RepeatedEventControlSyntax {
                    repeat,
                    open_paren,
                    expr: Box::new(expr),
                    close_paren,
                    event_control,
                }
                .into()
            }
            _ => {
                let loc = self.base.peek().location();
                DelaySyntax {
                    kind: SyntaxKind::DelayControl,
                    hash: Token::new_missing(TokenKind::Hash, loc),
                    delay_value: Box::new(
                        LiteralExpressionSyntax {
                            kind: SyntaxKind::IntegerLiteralExpression,
                            literal: Token::new_missing(TokenKind::IntegerLiteral, loc),
                        }
                        .into(),
                    ),
                }
                .into()
            }
        }
    }

    pub fn parse_event_control(&mut self) -> SyntaxNode {
        let at = self.base.expect(TokenKind::At);
        if self.base.peek_kind() == TokenKind::Star {
            let star = self.base.consume();
            return ImplicitEventControlSyntax {
                at,
                open_paren: Token::empty(),
                star,
                close_paren: Token::empty(),
            }
            .into();
        }
        if self.base.peek_kind() == TokenKind::OpenParenthesis {
            if self.base.peek_kind_at(1) == TokenKind::Star
                && self.base.peek_kind_at(2) == TokenKind::CloseParenthesis
            {
                let open_paren = self.base.consume();
                let star = self.base.consume();
                let close_paren = self.base.consume();
                return ImplicitEventControlSyntax {
                    at,
                    open_paren,
                    star,
                    close_paren,
                }
                .into();
            }
            let open_paren = self.base.consume();
            let inner = self.parse_event_expression();
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            let paren: SyntaxNode = ParenthesizedEventExpressionSyntax {
                open_paren,
                expr: Box::new(inner),
                close_paren,
            }
            .into();
            return EventControlWithExpressionSyntax {
                at,
                expr: Box::new(paren),
            }
            .into();
        }
        if self.base.peek_kind() == TokenKind::SystemIdentifier {
            let system_identifier = self.base.consume();
            return EventControlSyntax {
                at,
                event_name: Box::new(SystemNameSyntax { system_identifier }.into()),
            }
            .into();
        }
        let event_name = self.parse_name();
        EventControlSyntax {
            at,
            event_name: Box::new(event_name),
        }
        .into()
    }

    pub fn parse_event_expression(&mut self) -> SyntaxNode {
        let mut left = self.parse_primary_event_expression();
        while matches!(self.base.peek_kind(), TokenKind::OrKeyword | TokenKind::Comma) {
            let operator_token = self.base.consume();
            let right = self.parse_primary_event_expression();
            left = BinaryEventExpressionSyntax {
                left: Box::new(left),
                operator_token,
                right: Box::new(right),
            }
            .into();
        }
        left
    }

    fn parse_event_expression_no_comma(&mut self) -> SyntaxNode {
        let mut left = self.parse_primary_event_expression();
        while self.base.peek_kind() == TokenKind::OrKeyword {
            let operator_token = self.base.consume();
            let right = self.parse_primary_event_expression();
            left = BinaryEventExpressionSyntax {
                left: Box::new(left),
                operator_token,
                right: Box::new(right),
            }
            .into();
        }
        left
    }

    fn is_parenthesized_event_expr(&mut self, in_event_control: bool) -> bool {
        if self.base.peek_kind() != TokenKind::OpenParenthesis {
            return false;
        }
        let mut depth: i32 = 0;
        let mut has_event_op = false;
        let mut has_disqualifying = false;
        let mut i = 0usize;
        loop {
            let k = self.base.peek_kind_at(i);
            if k == TokenKind::EndOfFile {
                return false;
            }
            if k == TokenKind::OpenParenthesis {
                depth += 1;
            } else if k == TokenKind::CloseParenthesis {
                depth -= 1;
                if depth == 0 {
                    if has_disqualifying {
                        return false;
                    }
                    let after = self.base.peek_kind_at(i + 1);
                    // If followed by an expression operator (like `&&`, `||`, `+`, `==`, `?`),
                    // this `(...)` is a parenthesized value expression (e.g. `@((a) && (b))`), not an event!
                    if SyntaxFacts::get_binary_expression(after) != SyntaxKind::Unknown
                        || matches!(
                            after,
                            TokenKind::Question | TokenKind::Dot | TokenKind::OpenBracket
                        )
                    {
                        return false;
                    }
                    if in_event_control {
                        return has_event_op
                            || matches!(
                                after,
                                TokenKind::OrKeyword
                                    | TokenKind::Comma
                                    | TokenKind::CloseParenthesis
                            );
                    }
                    return has_event_op;
                }
            } else if depth >= 1 {
                if matches!(
                    k,
                    TokenKind::PosEdgeKeyword
                        | TokenKind::NegEdgeKeyword
                        | TokenKind::EdgeKeyword
                        | TokenKind::IffKeyword
                ) {
                    has_event_op = true;
                } else if in_event_control && matches!(k, TokenKind::OrKeyword | TokenKind::Comma) {
                    has_event_op = true;
                } else if !in_event_control
                    && matches!(
                        k,
                        TokenKind::DoubleHash
                            | TokenKind::AndKeyword
                            | TokenKind::IntersectKeyword
                            | TokenKind::WithinKeyword
                            | TokenKind::ThroughoutKeyword
                            | TokenKind::FirstMatchKeyword
                            | TokenKind::OrMinusArrow
                            | TokenKind::OrEqualsArrow
                            | TokenKind::HashMinusHash
                            | TokenKind::HashEqualsHash
                    )
                {
                    has_disqualifying = true;
                }
            }
            i += 1;
        }
    }

    fn parse_primary_event_expression(&mut self) -> SyntaxNode {
        if self.base.peek_kind() == TokenKind::OpenParenthesis
            && self.is_parenthesized_event_expr(true)
        {
            let open_paren = self.base.consume();
            let expr = self.parse_event_expression();
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            return ParenthesizedEventExpressionSyntax {
                open_paren,
                expr: Box::new(expr),
                close_paren,
            }
            .into();
        }
        let edge = match self.base.peek_kind() {
            TokenKind::PosEdgeKeyword | TokenKind::NegEdgeKeyword | TokenKind::EdgeKeyword => {
                self.base.consume()
            }
            _ => Token::empty(),
        };
        let expr = self.parse_expression();
        let iff_clause = if self.base.peek_kind() == TokenKind::IffKeyword {
            let iff = self.base.consume();
            let cond = self.parse_expression();
            Some(Box::new(IffEventClauseSyntax {
                iff,
                expr: Box::new(cond),
            }))
        } else {
            None
        };
        SignalEventExpressionSyntax {
            edge,
            expr: Box::new(expr),
            iff_clause,
        }
        .into()
    }

    // --- SVA Sequence & Property Expressions ---

    pub fn parse_property_spec(&mut self) -> PropertySpecSyntax {
        let clocking = if self.base.peek_kind() == TokenKind::At {
            Some(Box::new(self.parse_event_control()))
        } else {
            None
        };
        let disable = if self.base.peek_kind() == TokenKind::DisableKeyword
            && self.base.peek_kind_at(1) == TokenKind::IffKeyword
        {
            let disable = self.base.consume();
            let iff = self.base.consume();
            let open_paren = self.base.expect(TokenKind::OpenParenthesis);
            let expr = self.parse_expression();
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            Some(Box::new(DisableIffSyntax {
                disable,
                iff,
                open_paren,
                expr: Box::new(expr),
                close_paren,
            }))
        } else {
            None
        };
        let expr = self.parse_property_expr();
        PropertySpecSyntax {
            clocking,
            disable,
            expr: Box::new(expr),
        }
    }

    pub fn parse_property_expr(&mut self) -> SyntaxNode {
        self.parse_property_sub_expr(0)
    }

    fn parse_property_sub_expr(&mut self, min_prec: u32) -> SyntaxNode {
        if !self.base.enter_recursion() {
            return SimplePropertyExprSyntax {
                expr: Box::new(self.parse_sequence_expr()),
            }
            .into();
        }

        let mut left = self.parse_property_prefix();

        loop {
            let kind = self.base.peek_kind();
            let bin_kind = SyntaxFacts::get_binary_property_expr(kind);
            if bin_kind == SyntaxKind::Unknown {
                break;
            }
            let prec = SyntaxFacts::get_precedence(bin_kind);
            if prec == 0 || prec < min_prec {
                break;
            }
            let op = self.base.consume();
            let next_prec = if SyntaxFacts::is_right_associative(bin_kind) {
                prec
            } else {
                prec + 1
            };
            let right = self.parse_property_sub_expr(next_prec);
            left = BinaryPropertyExprSyntax {
                kind: bin_kind,
                left: Box::new(left),
                op,
                right: Box::new(right),
            }
            .into();
        }

        self.base.leave_recursion();
        left
    }

    fn is_property_expr_start_at(&mut self, idx: usize) -> bool {
        match self.base.peek_kind_at(idx) {
            TokenKind::NotKeyword
            | TokenKind::StrongKeyword
            | TokenKind::WeakKeyword
            | TokenKind::NextTimeKeyword
            | TokenKind::SNextTimeKeyword
            | TokenKind::AlwaysKeyword
            | TokenKind::SAlwaysKeyword
            | TokenKind::EventuallyKeyword
            | TokenKind::SEventuallyKeyword
            | TokenKind::AcceptOnKeyword
            | TokenKind::RejectOnKeyword
            | TokenKind::SyncAcceptOnKeyword
            | TokenKind::SyncRejectOnKeyword
            | TokenKind::IfKeyword
            | TokenKind::CaseKeyword => true,
            TokenKind::OpenParenthesis => self.is_parenthesized_property_expr(idx),
            _ => false,
        }
    }

    fn is_parenthesized_property_expr(&mut self, start_idx: usize) -> bool {
        if self.base.peek_kind_at(start_idx) != TokenKind::OpenParenthesis {
            return false;
        }
        let mut depth: i32 = 0;
        let mut has_prop_op = false;
        let mut has_seq_only_op = false;
        let mut i = start_idx;
        loop {
            let k = self.base.peek_kind_at(i);
            if k == TokenKind::EndOfFile {
                return false;
            }
            if k == TokenKind::OpenParenthesis {
                depth += 1;
            } else if k == TokenKind::CloseParenthesis {
                depth -= 1;
                if depth == 0 {
                    let after = self.base.peek_kind_at(i + 1);
                    if after == TokenKind::OpenBracket {
                        let ak1 = self.base.peek_kind_at(i + 2);
                        if matches!(ak1, TokenKind::Star | TokenKind::MinusArrow | TokenKind::Equals)
                            || (ak1 == TokenKind::Plus
                                && self.base.peek_kind_at(i + 3) == TokenKind::CloseBracket)
                        {
                            return false;
                        }
                    }
                    if matches!(
                        after,
                        TokenKind::DoubleHash
                            | TokenKind::IntersectKeyword
                            | TokenKind::WithinKeyword
                            | TokenKind::ThroughoutKeyword
                    ) {
                        return false;
                    }
                    return has_prop_op && !has_seq_only_op;
                }
            } else if depth >= 1 {
                if !matches!(k, TokenKind::AndKeyword | TokenKind::OrKeyword)
                    && SyntaxFacts::get_binary_property_expr(k) != SyntaxKind::Unknown
                {
                    has_prop_op = true;
                } else {
                    match k {
                        TokenKind::NotKeyword
                        | TokenKind::StrongKeyword
                        | TokenKind::WeakKeyword
                        | TokenKind::NextTimeKeyword
                        | TokenKind::SNextTimeKeyword
                        | TokenKind::AlwaysKeyword
                        | TokenKind::SAlwaysKeyword
                        | TokenKind::EventuallyKeyword
                        | TokenKind::SEventuallyKeyword
                        | TokenKind::AcceptOnKeyword
                        | TokenKind::RejectOnKeyword
                        | TokenKind::SyncAcceptOnKeyword
                        | TokenKind::SyncRejectOnKeyword
                        | TokenKind::IfKeyword
                        | TokenKind::CaseKeyword => {
                            has_prop_op = true;
                        }
                        TokenKind::PosEdgeKeyword
                        | TokenKind::NegEdgeKeyword
                        | TokenKind::EdgeKeyword => {
                            if depth == 1 {
                                has_prop_op = false;
                                has_seq_only_op = true;
                            }
                        }
                        _ => {}
                    }
                }
            }
            i += 1;
        }
    }

    fn is_parenthesized_sequence_expr(&mut self) -> bool {
        if self.base.peek_kind() != TokenKind::OpenParenthesis {
            return false;
        }
        let mut depth: i32 = 0;
        let mut has_seq_op = false;
        let mut i = 0usize;
        loop {
            let k = self.base.peek_kind_at(i);
            if k == TokenKind::EndOfFile {
                return false;
            }
            if k == TokenKind::OpenParenthesis {
                depth += 1;
            } else if k == TokenKind::CloseParenthesis {
                depth -= 1;
                if depth == 0 {
                    let after = self.base.peek_kind_at(i + 1);
                    if after == TokenKind::OpenBracket {
                        let ak1 = self.base.peek_kind_at(i + 2);
                        if matches!(ak1, TokenKind::Star | TokenKind::MinusArrow | TokenKind::Equals)
                            || (ak1 == TokenKind::Plus
                                && self.base.peek_kind_at(i + 3) == TokenKind::CloseBracket)
                        {
                            return true;
                        }
                    }
                    return has_seq_op;
                }
            } else if depth >= 1 && k == TokenKind::OpenBracket {
                let k1 = self.base.peek_kind_at(i + 1);
                if matches!(k1, TokenKind::Star | TokenKind::MinusArrow | TokenKind::Equals)
                    || (k1 == TokenKind::Plus
                        && self.base.peek_kind_at(i + 2) == TokenKind::CloseBracket)
                {
                    has_seq_op = true;
                }
            } else if depth == 1 {
                if matches!(
                    k,
                    TokenKind::DoubleHash
                        | TokenKind::Comma
                        | TokenKind::FirstMatchKeyword
                        | TokenKind::AndKeyword
                        | TokenKind::OrKeyword
                        | TokenKind::IntersectKeyword
                        | TokenKind::WithinKeyword
                        | TokenKind::ThroughoutKeyword
                        | TokenKind::At
                ) {
                    has_seq_op = true;
                }
            } else if depth > 1
                && matches!(
                    k,
                    TokenKind::DoubleHash
                        | TokenKind::AndKeyword
                        | TokenKind::OrKeyword
                        | TokenKind::IntersectKeyword
                        | TokenKind::WithinKeyword
                        | TokenKind::ThroughoutKeyword
                        | TokenKind::FirstMatchKeyword
                )
            {
                has_seq_op = true;
            }
            i += 1;
        }
    }

    fn parse_property_prefix(&mut self) -> SyntaxNode {
        match self.base.peek_kind() {
            TokenKind::OpenParenthesis => {
                if self.is_parenthesized_property_expr(0) {
                    let open_paren = self.base.consume();
                    let expr = self.parse_property_expr();
                    let match_list = self.parse_sequence_match_list();
                    let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                    return ParenthesizedPropertyExprSyntax {
                        open_paren,
                        expr: Box::new(expr),
                        match_list,
                        close_paren,
                    }
                    .into();
                }
                let seq = self.parse_sequence_expr();
                SimplePropertyExprSyntax {
                    expr: Box::new(seq),
                }
                .into()
            }
            TokenKind::At => {
                let event = self.parse_event_control();
                let expr = Some(Box::new(self.parse_property_expr()));
                ClockingPropertyExprSyntax {
                    event: Box::new(event),
                    expr,
                }
                .into()
            }
            TokenKind::StrongKeyword | TokenKind::WeakKeyword => {
                let keyword = self.base.consume();
                let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                let expr = self.parse_sequence_expr();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                StrongWeakPropertyExprSyntax {
                    keyword,
                    open_paren,
                    expr: Box::new(expr),
                    close_paren,
                }
                .into()
            }
            TokenKind::NotKeyword => {
                let op = self.base.consume();
                let expr = self.parse_property_expr();
                UnaryPropertyExprSyntax {
                    op,
                    expr: Box::new(expr),
                }
                .into()
            }
            TokenKind::NextTimeKeyword
            | TokenKind::SNextTimeKeyword
            | TokenKind::AlwaysKeyword
            | TokenKind::SAlwaysKeyword
            | TokenKind::EventuallyKeyword
            | TokenKind::SEventuallyKeyword => {
                let op = self.base.consume();
                if self.base.peek_kind() == TokenKind::OpenBracket {
                    let open_bracket = self.base.consume();
                    let selector = if self.base.peek_kind() == TokenKind::CloseBracket {
                        None
                    } else {
                        Some(Box::new(self.parse_selector()))
                    };
                    let close_bracket = self.base.expect(TokenKind::CloseBracket);
                    let expr = self.parse_property_expr();
                    UnarySelectPropertyExprSyntax {
                        op,
                        open_bracket,
                        selector,
                        close_bracket,
                        expr: Box::new(expr),
                    }
                    .into()
                } else {
                    let expr = self.parse_property_expr();
                    UnaryPropertyExprSyntax {
                        op,
                        expr: Box::new(expr),
                    }
                    .into()
                }
            }
            TokenKind::AcceptOnKeyword
            | TokenKind::RejectOnKeyword
            | TokenKind::SyncAcceptOnKeyword
            | TokenKind::SyncRejectOnKeyword => {
                let keyword = self.base.consume();
                let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                let condition = self.parse_expression();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                let expr = self.parse_property_expr();
                AcceptOnPropertyExprSyntax {
                    keyword,
                    open_paren,
                    condition: Box::new(condition),
                    close_paren,
                    expr: Box::new(expr),
                }
                .into()
            }
            TokenKind::IfKeyword => {
                let if_keyword = self.base.consume();
                let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                let condition = self.parse_expression();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                let expr = self.parse_property_expr();
                let else_clause = if self.base.peek_kind() == TokenKind::ElseKeyword {
                    let else_keyword = self.base.consume();
                    let else_expr = self.parse_property_expr();
                    Some(Box::new(ElsePropertyClauseSyntax {
                        else_keyword,
                        expr: Box::new(else_expr),
                    }))
                } else {
                    None
                };
                ConditionalPropertyExprSyntax {
                    if_keyword,
                    open_paren,
                    condition: Box::new(condition),
                    close_paren,
                    expr: Box::new(expr),
                    else_clause,
                }
                .into()
            }
            TokenKind::CaseKeyword => {
                let case_keyword = self.base.consume();
                let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                let expr = self.parse_expression();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                let mut items = Vec::new();
                while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndCaseKeyword {
                    let before = self.base.peek().location();
                    if self.base.peek_kind() == TokenKind::DefaultKeyword {
                        let default_keyword = self.base.consume();
                        let colon = self.base.consume_if_or_empty(TokenKind::Colon);
                        let item_expr = self.parse_property_expr();
                        let semi = self.base.consume_if_or_empty(TokenKind::Semicolon);
                        items.push(
                            DefaultPropertyCaseItemSyntax {
                                default_keyword,
                                colon,
                                expr: Box::new(item_expr),
                                semi,
                            }
                            .into(),
                        );
                    } else {
                        let expressions = self.parse_expression_list(TokenKind::Colon);
                        let colon = self.base.expect(TokenKind::Colon);
                        let item_expr = self.parse_property_expr();
                        let semi = self.base.expect(TokenKind::Semicolon);
                        items.push(
                            StandardPropertyCaseItemSyntax {
                                expressions,
                                colon,
                                expr: Box::new(item_expr),
                                semi,
                            }
                            .into(),
                        );
                    }
                    if self.base.peek().location() == before {
                        self.base.skip_token();
                    }
                }
                let endcase = self.base.expect(TokenKind::EndCaseKeyword);
                CasePropertyExprSyntax {
                    case_keyword,
                    open_paren,
                    expr: Box::new(expr),
                    close_paren,
                    items: SyntaxList::new(items),
                    endcase,
                }
                .into()
            }
            _ => {
                let seq = self.parse_sequence_expr();
                SimplePropertyExprSyntax {
                    expr: Box::new(seq),
                }
                .into()
            }
        }
    }

    pub fn parse_sequence_expr(&mut self) -> SyntaxNode {
        self.parse_sequence_sub_expr(0)
    }

    fn parse_sequence_sub_expr(&mut self, min_prec: u32) -> SyntaxNode {
        let mut left = self.parse_sequence_delayed();

        loop {
            let kind = self.base.peek_kind();
            if matches!(kind, TokenKind::AndKeyword | TokenKind::OrKeyword)
                && self.is_property_expr_start_at(1)
            {
                break;
            }
            let bin_kind = SyntaxFacts::get_binary_sequence_expr(kind);
            if bin_kind == SyntaxKind::Unknown {
                break;
            }
            let prec = SyntaxFacts::get_precedence(bin_kind);
            if prec == 0 || prec < min_prec {
                break;
            }
            let op = self.base.consume();
            let next_prec = if SyntaxFacts::is_right_associative(bin_kind) {
                prec
            } else {
                prec + 1
            };
            let right = self.parse_sequence_sub_expr(next_prec);
            left = BinarySequenceExprSyntax {
                kind: bin_kind,
                left: Box::new(left),
                op,
                right: Box::new(right),
            }
            .into();
        }
        left
    }

    fn parse_sequence_delayed(&mut self) -> SyntaxNode {
        if self.base.peek_kind() == TokenKind::DoubleHash {
            let mut elements = Vec::new();
            while self.base.peek_kind() == TokenKind::DoubleHash {
                elements.push(self.parse_delayed_sequence_element());
            }
            return DelayedSequenceExprSyntax {
                first: None,
                elements: SyntaxList::new(elements),
            }
            .into();
        }

        let first = self.parse_sequence_primary();
        if self.base.peek_kind() == TokenKind::DoubleHash {
            let mut elements = Vec::new();
            while self.base.peek_kind() == TokenKind::DoubleHash {
                elements.push(self.parse_delayed_sequence_element());
            }
            return DelayedSequenceExprSyntax {
                first: Some(Box::new(first)),
                elements: SyntaxList::new(elements),
            }
            .into();
        }
        first
    }

    fn parse_delayed_sequence_element(&mut self) -> DelayedSequenceElementSyntax {
        let double_hash = self.base.expect(TokenKind::DoubleHash);
        let (delay_val, open_bracket, op, range, close_bracket) =
            if self.base.peek_kind() == TokenKind::OpenBracket {
                let ob = self.base.consume();
                let op_tok = match self.base.peek_kind() {
                    TokenKind::Star | TokenKind::Plus => self.base.consume(),
                    _ => Token::empty(),
                };
                let rng = if op_tok.is_empty() && self.base.peek_kind() != TokenKind::CloseBracket {
                    Some(Box::new(self.parse_selector()))
                } else {
                    None
                };
                let cb = self.base.expect(TokenKind::CloseBracket);
                (None, ob, op_tok, rng, cb)
            } else {
                let dv = self.parse_delay_value();
                (
                    Some(Box::new(dv)),
                    Token::empty(),
                    Token::empty(),
                    None,
                    Token::empty(),
                )
            };
        let expr = self.parse_sequence_primary();
        DelayedSequenceElementSyntax {
            double_hash,
            delay_val,
            open_bracket,
            op,
            range,
            close_bracket,
            expr: Box::new(expr),
        }
    }

    fn parse_sequence_primary(&mut self) -> SyntaxNode {
        match self.base.peek_kind() {
            TokenKind::OpenParenthesis => {
                if self.is_parenthesized_event_expr(false) {
                    let open_paren = self.base.consume();
                    let ev = self.parse_event_expression();
                    let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                    let paren: SyntaxNode = ParenthesizedEventExpressionSyntax {
                        open_paren,
                        expr: Box::new(ev),
                        close_paren,
                    }
                    .into();
                    let ec: SyntaxNode = EventControlWithExpressionSyntax {
                        at: Token::empty(),
                        expr: Box::new(paren),
                    }
                    .into();
                    return ClockingPropertyExprSyntax {
                        event: Box::new(ec),
                        expr: None,
                    }
                    .into();
                }
                if self.is_parenthesized_sequence_expr() {
                    let open_paren = self.base.consume();
                    let expr = self.parse_sequence_expr();
                    let match_list = self.parse_sequence_match_list();
                    let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                    let repetition = self.parse_sequence_repetition();
                    return ParenthesizedSequenceExprSyntax {
                        open_paren,
                        expr: Box::new(expr),
                        match_list,
                        close_paren,
                        repetition,
                    }
                    .into();
                }
                let mut opts = ExprOptions::default();
                opts.in_sequence = true;
                let expr = self.parse_sub_expression(opts, 0);
                let repetition = self.parse_sequence_repetition();
                SimpleSequenceExprSyntax {
                    expr: Box::new(expr),
                    repetition,
                }
                .into()
            }
            TokenKind::FirstMatchKeyword => {
                let first_match = self.base.consume();
                let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                let expr = self.parse_sequence_expr();
                let match_list = self.parse_sequence_match_list();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                FirstMatchSequenceExprSyntax {
                    first_match,
                    open_paren,
                    expr: Box::new(expr),
                    match_list,
                    close_paren,
                }
                .into()
            }
            TokenKind::At => {
                let event = self.parse_event_control();
                let expr = self.parse_sequence_primary();
                ClockingSequenceExprSyntax {
                    event: Box::new(event),
                    expr: Box::new(expr),
                }
                .into()
            }
            TokenKind::PosEdgeKeyword | TokenKind::NegEdgeKeyword | TokenKind::EdgeKeyword => {
                let ev = self.parse_event_expression_no_comma();
                let ec: SyntaxNode = EventControlWithExpressionSyntax {
                    at: Token::empty(),
                    expr: Box::new(ev),
                }
                .into();
                ClockingPropertyExprSyntax {
                    event: Box::new(ec),
                    expr: None,
                }
                .into()
            }
            _ => {
                let mut opts = ExprOptions::default();
                opts.in_sequence = true;
                let expr = self.parse_sub_expression(opts, 0);
                let repetition = self.parse_sequence_repetition();
                SimpleSequenceExprSyntax {
                    expr: Box::new(expr),
                    repetition,
                }
                .into()
            }
        }
    }

    fn parse_sequence_match_list(&mut self) -> Option<Box<SequenceMatchListSyntax>> {
        if self.base.peek_kind() != TokenKind::Comma {
            return None;
        }
        let comma = self.base.consume();
        let mut items = SeparatedSyntaxList::empty();
        loop {
            items.push_node(self.parse_expression_or_assignment());
            if let Some(c) = self.base.consume_if(TokenKind::Comma) {
                items.push_token(c);
            } else {
                break;
            }
        }
        Some(Box::new(SequenceMatchListSyntax { comma, items }))
    }

    fn parse_sequence_repetition(&mut self) -> Option<Box<SequenceRepetitionSyntax>> {
        if self.base.peek_kind() == TokenKind::OpenBracket
            && matches!(
                self.base.peek_kind_at(1),
                TokenKind::Star | TokenKind::Plus | TokenKind::MinusArrow | TokenKind::Equals
            )
        {
            let open_bracket = self.base.consume();
            let op = self.base.consume();
            let selector = if self.base.peek_kind() == TokenKind::CloseBracket {
                None
            } else {
                Some(Box::new(self.parse_selector()))
            };
            let close_bracket = self.base.expect(TokenKind::CloseBracket);
            Some(Box::new(SequenceRepetitionSyntax {
                open_bracket,
                op,
                selector,
                close_bracket,
            }))
        } else {
            None
        }
    }
}
