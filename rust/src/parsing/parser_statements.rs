//! SystemVerilog statement parser.
//! Ported from upstream vfe::parsing::Parser (Parser_statements.cpp).

use crate::diagnostics::DiagCode;
use crate::parsing::parser::{ExprOptions, NameOptions, Parser};
use crate::parsing::token::Token;
use crate::parsing::token_kind::TokenKind;
use crate::syntax::all_syntax::*;
use crate::syntax::syntax_facts::SyntaxFacts;
use crate::syntax::syntax_kind::SyntaxKind;
use crate::syntax::syntax_node::{SeparatedSyntaxList, SyntaxList};

impl<'a> Parser<'a> {
    pub fn parse_statement(&mut self) -> SyntaxNode {
        if !self.base.enter_recursion() {
            return EmptyStatementSyntax {
                label: None,
                attributes: SyntaxList::empty(),
                semicolon: Token::new_missing(TokenKind::Semicolon, self.base.peek().location()),
            }
            .into();
        }

        let label = self.parse_named_label();
        let attributes = self.parse_attributes();
        let stmt = self.parse_statement_inner(label, attributes);
        self.base.leave_recursion();
        stmt
    }

    fn parse_statement_inner(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let mut unique_or_priority = Token::empty();
        if matches!(
            self.base.peek_kind(),
            TokenKind::UniqueKeyword | TokenKind::Unique0Keyword | TokenKind::PriorityKeyword
        ) {
            unique_or_priority = self.base.consume();
        }

        let kind = self.base.peek_kind();
        match kind {
            TokenKind::Semicolon => {
                let semicolon = self.base.consume();
                EmptyStatementSyntax {
                    label,
                    attributes,
                    semicolon,
                }
                .into()
            }
            TokenKind::BeginKeyword => self.parse_block_statement(label, attributes, true),
            TokenKind::ForkKeyword => self.parse_block_statement(label, attributes, false),
            TokenKind::IfKeyword => {
                self.parse_conditional_statement(label, attributes, unique_or_priority)
            }
            TokenKind::CaseKeyword | TokenKind::CaseXKeyword | TokenKind::CaseZKeyword => {
                self.parse_case_statement(label, attributes, unique_or_priority)
            }
            TokenKind::ForKeyword => self.parse_for_statement(label, attributes),
            TokenKind::ForeachKeyword => self.parse_foreach_statement(label, attributes),
            TokenKind::WhileKeyword | TokenKind::RepeatKeyword => {
                self.parse_loop_statement(label, attributes)
            }
            TokenKind::DoKeyword => self.parse_do_while_statement(label, attributes),
            TokenKind::ForeverKeyword => {
                let forever_keyword = self.base.consume();
                let statement = self.parse_statement();
                ForeverStatementSyntax {
                    label,
                    attributes,
                    forever_keyword,
                    statement: Box::new(statement),
                }
                .into()
            }
            TokenKind::ReturnKeyword => {
                let return_keyword = self.base.consume();
                let return_value = if self.base.peek_kind() == TokenKind::Semicolon {
                    None
                } else {
                    Some(Box::new(self.parse_expression()))
                };
                let semi = self.base.expect(TokenKind::Semicolon);
                ReturnStatementSyntax {
                    label,
                    attributes,
                    return_keyword,
                    return_value,
                    semi,
                }
                .into()
            }
            TokenKind::BreakKeyword | TokenKind::ContinueKeyword => {
                let break_or_continue = self.base.consume();
                let semi = self.base.expect(TokenKind::Semicolon);
                JumpStatementSyntax {
                    label,
                    attributes,
                    break_or_continue,
                    semi,
                }
                .into()
            }
            TokenKind::DisableKeyword => self.parse_disable_statement(label, attributes),
            TokenKind::WaitKeyword => self.parse_wait_statement(label, attributes),
            TokenKind::WaitOrderKeyword => self.parse_wait_order_statement(label, attributes),
            TokenKind::AssignKeyword | TokenKind::ForceKeyword => {
                let keyword = self.base.consume();
                let stmt_kind = if keyword.kind == TokenKind::AssignKeyword {
                    SyntaxKind::ProceduralAssignStatement
                } else {
                    SyntaxKind::ProceduralForceStatement
                };
                let expr = self.parse_expression_or_assignment();
                let semi = self.base.expect(TokenKind::Semicolon);
                ProceduralAssignStatementSyntax {
                    kind: stmt_kind,
                    label,
                    attributes,
                    keyword,
                    expr: Box::new(expr),
                    semi,
                }
                .into()
            }
            TokenKind::DeassignKeyword | TokenKind::ReleaseKeyword => {
                let keyword = self.base.consume();
                let stmt_kind = if keyword.kind == TokenKind::DeassignKeyword {
                    SyntaxKind::ProceduralDeassignStatement
                } else {
                    SyntaxKind::ProceduralReleaseStatement
                };
                let variable = self.parse_expression();
                let semi = self.base.expect(TokenKind::Semicolon);
                ProceduralDeassignStatementSyntax {
                    kind: stmt_kind,
                    label,
                    attributes,
                    keyword,
                    variable: Box::new(variable),
                    semi,
                }
                .into()
            }
            TokenKind::MinusArrow | TokenKind::MinusDoubleArrow => {
                let trigger = self.base.consume();
                let stmt_kind = if trigger.kind == TokenKind::MinusArrow {
                    SyntaxKind::BlockingEventTriggerStatement
                } else {
                    SyntaxKind::NonblockingEventTriggerStatement
                };
                let timing = if stmt_kind == SyntaxKind::NonblockingEventTriggerStatement
                    && SyntaxFacts::is_possible_delay_or_event_control(self.base.peek_kind())
                {
                    Some(Box::new(self.parse_timing_control()))
                } else {
                    None
                };
                let name = self.parse_name();
                let semi = self.base.expect(TokenKind::Semicolon);
                EventTriggerStatementSyntax {
                    kind: stmt_kind,
                    label,
                    attributes,
                    trigger,
                    timing,
                    name: Box::new(name),
                    semi,
                }
                .into()
            }
            TokenKind::Hash | TokenKind::DoubleHash | TokenKind::At => {
                let timing_control = self.parse_timing_control();
                let statement = self.parse_statement();
                TimingControlStatementSyntax {
                    label,
                    attributes,
                    timing_control: Box::new(timing_control),
                    statement: Box::new(statement),
                }
                .into()
            }
            TokenKind::VoidKeyword if self.base.peek_kind_at(1) == TokenKind::Apostrophe => {
                let void_keyword = self.base.consume();
                let apostrophe = self.base.consume();
                let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                let expr = self.parse_expression_or_assignment();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                let semi = self.base.expect(TokenKind::Semicolon);
                VoidCastedCallStatementSyntax {
                    label,
                    attributes,
                    void_keyword,
                    apostrophe,
                    open_paren,
                    expr: Box::new(expr),
                    close_paren,
                    semi,
                }
                .into()
            }
            TokenKind::AssertKeyword
            | TokenKind::AssumeKeyword
            | TokenKind::CoverKeyword
            | TokenKind::RestrictKeyword
            | TokenKind::ExpectKeyword => self.parse_assertion_statement(label, attributes),
            TokenKind::RandCaseKeyword => self.parse_randcase_statement(label, attributes),
            TokenKind::RandSequenceKeyword => self.parse_randsequence_statement(label, attributes),
            _ => {
                if self.is_hierarchy_instantiation(0) || self.is_scoped_checker_instantiation(0) {
                    let instance = self.parse_checker_instantiation(SyntaxList::empty());
                    return CheckerInstanceStatementSyntax {
                        label,
                        attributes,
                        instance: Box::new(instance),
                    }
                    .into();
                }
                let expr = self.parse_expression_or_assignment();
                let semi = self.base.expect(TokenKind::Semicolon);
                ExpressionStatementSyntax {
                    label,
                    attributes,
                    expr: Box::new(expr),
                    semi,
                }
                .into()
            }
        }
    }

    pub fn parse_block_items(&mut self, is_end: impl Fn(TokenKind) -> bool) -> SyntaxList<SyntaxNode> {
        let mut items = Vec::new();
        while !self.base.is_at_end() && !is_end(self.base.peek_kind()) {
            let item = self.parse_block_item();
            items.push(item);
        }
        SyntaxList::new(items)
    }

    fn parse_block_item(&mut self) -> SyntaxNode {
        let k = self.base.peek_kind();
        // Check for block-local declarations
        match k {
            TokenKind::ParameterKeyword | TokenKind::LocalParamKeyword => {
                return self.parse_parameter_declaration_statement(SyntaxList::empty());
            }
            TokenKind::TypedefKeyword => {
                return self.parse_typedef_declaration(SyntaxList::empty());
            }
            TokenKind::NetTypeKeyword => {
                return self.parse_nettype_declaration(SyntaxList::empty());
            }
            TokenKind::ImportKeyword => {
                return self.parse_package_import_declaration(SyntaxList::empty());
            }
            TokenKind::LetKeyword => {
                return self.parse_let_declaration(SyntaxList::empty());
            }
            TokenKind::ConstKeyword if self.base.peek_kind_at(1) == TokenKind::RefKeyword => {
                return self.parse_port_declaration(SyntaxList::empty());
            }
            _ => {}
        }

        if self.is_variable_declaration() {
            return self.parse_data_declaration(SyntaxList::empty());
        }

        // Check for attribute-prefixed block declaration or statement
        if k == TokenKind::OpenParenthesis && self.base.peek_kind_at(1) == TokenKind::Star {
            let attrs = self.parse_attributes();
            if self.is_variable_declaration() {
                return self.parse_data_declaration(attrs);
            }
            return self.parse_statement_inner(None, attrs);
        }

        if !SyntaxFacts::is_possible_statement(k) {
            let loc = self.base.peek().location();
            self.base.add_diag(DiagCode::ExpectedStatement, loc);
            self.base.skip_token();
            return EmptyStatementSyntax {
                label: None,
                attributes: SyntaxList::empty(),
                semicolon: Token::new_missing(TokenKind::Semicolon, loc),
            }
            .into();
        }

        self.parse_statement()
    }

    fn parse_block_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
        is_sequential: bool,
    ) -> SyntaxNode {
        let begin = self.base.consume();
        let block_name = self.parse_named_block_clause();
        let items = if is_sequential {
            self.parse_block_items(|k| k == TokenKind::EndKeyword)
        } else {
            self.parse_block_items(|k| {
                matches!(
                    k,
                    TokenKind::JoinKeyword | TokenKind::JoinAnyKeyword | TokenKind::JoinNoneKeyword
                )
            })
        };
        let end = if is_sequential {
            self.base.expect(TokenKind::EndKeyword)
        } else {
            match self.base.peek_kind() {
                TokenKind::JoinKeyword | TokenKind::JoinAnyKeyword | TokenKind::JoinNoneKeyword => {
                    self.base.consume()
                }
                _ => self.base.expect(TokenKind::JoinKeyword),
            }
        };
        let end_block_name = self.parse_named_block_clause();
        BlockStatementSyntax {
            kind: if is_sequential {
                SyntaxKind::SequentialBlockStatement
            } else {
                SyntaxKind::ParallelBlockStatement
            },
            label,
            attributes,
            begin,
            block_name,
            items,
            end,
            end_block_name,
        }
        .into()
    }

    fn parse_conditional_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
        unique_or_priority: Token,
    ) -> SyntaxNode {
        let if_keyword = self.base.expect(TokenKind::IfKeyword);
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let predicate = self.parse_conditional_predicate();
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let statement = self.parse_statement();
        let else_clause = if self.base.peek_kind() == TokenKind::ElseKeyword {
            let else_keyword = self.base.consume();
            let clause = self.parse_statement();
            Some(Box::new(ElseClauseSyntax {
                else_keyword,
                clause: Box::new(clause),
            }))
        } else {
            None
        };
        ConditionalStatementSyntax {
            label,
            attributes,
            unique_or_priority,
            if_keyword,
            open_paren,
            predicate: Box::new(predicate),
            close_paren,
            statement: Box::new(statement),
            else_clause,
        }
        .into()
    }

    fn parse_case_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
        unique_or_priority: Token,
    ) -> SyntaxNode {
        let case_keyword = self.base.consume();
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let expr = self.parse_expression();
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let matches_or_inside = match self.base.peek_kind() {
            TokenKind::MatchesKeyword | TokenKind::InsideKeyword => self.base.consume(),
            _ => Token::empty(),
        };
        let is_matches = matches_or_inside.kind == TokenKind::MatchesKeyword;
        let is_inside = matches_or_inside.kind == TokenKind::InsideKeyword;

        let mut items = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndCaseKeyword {
            let before = self.base.consumed_count();
            if self.base.peek_kind() == TokenKind::DefaultKeyword {
                let default_keyword = self.base.consume();
                let colon = self.base.consume_if_or_empty(TokenKind::Colon);
                let clause = self.parse_statement();
                items.push(
                    DefaultCaseItemSyntax {
                        default_keyword,
                        colon,
                        clause: Box::new(clause),
                    }
                    .into(),
                );
            } else if is_matches {
                let pattern = self.parse_pattern();
                let (triple_and, guard_expr) = if self.base.peek_kind() == TokenKind::TripleAnd {
                    let ta = self.base.consume();
                    let ge = self.parse_expression();
                    (ta, Some(Box::new(ge)))
                } else {
                    (Token::empty(), None)
                };
                let colon = self.base.expect(TokenKind::Colon);
                let statement = self.parse_statement();
                items.push(
                    PatternCaseItemSyntax {
                        pattern: Box::new(pattern),
                        triple_and,
                        expr: guard_expr,
                        colon,
                        statement: Box::new(statement),
                    }
                    .into(),
                );
            } else {
                let mut expressions = SeparatedSyntaxList::empty();
                loop {
                    if self.base.is_at_end()
                        || matches!(
                            self.base.peek_kind(),
                            TokenKind::Colon | TokenKind::EndCaseKeyword
                        )
                    {
                        break;
                    }
                    let elem = if is_inside {
                        self.parse_value_range_element()
                    } else {
                        self.parse_expression()
                    };
                    expressions.push_node(elem);
                    if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                        expressions.push_token(comma);
                    } else {
                        break;
                    }
                }
                let colon = self.base.expect(TokenKind::Colon);
                let clause = self.parse_statement();
                items.push(
                    StandardCaseItemSyntax {
                        expressions,
                        colon,
                        clause: Box::new(clause),
                    }
                    .into(),
                );
            }
            if self.base.consumed_count() == before {
                self.base.skip_token();
            }
        }
        let endcase = self.base.expect(TokenKind::EndCaseKeyword);
        CaseStatementSyntax {
            label,
            attributes,
            unique_or_priority,
            case_keyword,
            open_paren,
            expr: Box::new(expr),
            close_paren,
            matches_or_inside,
            items: SyntaxList::new(items),
            endcase,
        }
        .into()
    }

    fn parse_for_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let for_keyword = self.base.expect(TokenKind::ForKeyword);
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let mut initializers = SeparatedSyntaxList::empty();
        if self.base.peek_kind() != TokenKind::Semicolon {
            let mut in_var_decl = false;
            loop {
                if self.base.is_at_end()
                    || matches!(
                        self.base.peek_kind(),
                        TokenKind::Semicolon | TokenKind::CloseParenthesis
                    )
                {
                    break;
                }
                if self.base.peek_kind() == TokenKind::VarKeyword || self.is_for_var_decl() {
                    in_var_decl = true;
                    let var_keyword = self.base.consume_if_or_empty(TokenKind::VarKeyword);
                    let dt = self.parse_data_type(false);
                    let decl = self.parse_declarator();
                    initializers.push_node(
                        ForVariableDeclarationSyntax {
                            var_keyword,
                            type_: Some(Box::new(dt)),
                            declarator: Box::new(decl),
                        }
                        .into(),
                    );
                } else if in_var_decl {
                    let decl = self.parse_declarator();
                    initializers.push_node(
                        ForVariableDeclarationSyntax {
                            var_keyword: Token::empty(),
                            type_: None,
                            declarator: Box::new(decl),
                        }
                        .into(),
                    );
                } else {
                    initializers.push_node(self.parse_expression_or_assignment());
                }
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    initializers.push_token(comma);
                } else {
                    break;
                }
            }
        }
        let semi1 = self.base.expect(TokenKind::Semicolon);
        let stop_expr = if self.base.peek_kind() == TokenKind::Semicolon {
            None
        } else {
            Some(Box::new(self.parse_expression()))
        };
        let semi2 = self.base.expect(TokenKind::Semicolon);
        let mut steps = SeparatedSyntaxList::empty();
        if self.base.peek_kind() != TokenKind::CloseParenthesis {
            loop {
                if self.base.is_at_end() || self.base.peek_kind() == TokenKind::CloseParenthesis {
                    break;
                }
                steps.push_node(self.parse_expression_or_assignment());
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    steps.push_token(comma);
                } else {
                    break;
                }
            }
        }
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let statement = self.parse_statement();
        ForLoopStatementSyntax {
            label,
            attributes,
            for_keyword,
            open_paren,
            initializers,
            semi1,
            stop_expr,
            semi2,
            steps,
            close_paren,
            statement: Box::new(statement),
        }
        .into()
    }

    fn is_for_var_decl(&mut self) -> bool {
        let k = self.base.peek_kind();
        if SyntaxFacts::get_integer_type(k) != SyntaxKind::Unknown
            || SyntaxFacts::get_keyword_type(k) != SyntaxKind::Unknown
            || matches!(
                k,
                TokenKind::EnumKeyword | TokenKind::StructKeyword | TokenKind::UnionKeyword
            )
        {
            return self.base.peek_kind_at(1) != TokenKind::Apostrophe;
        }
        if matches!(k, TokenKind::Identifier | TokenKind::UnitSystemName) {
            if let Some(after) = self.scan_qualified_name(0) {
                return self.base.peek_kind_at(after) == TokenKind::Identifier;
            }
        }
        false
    }

    pub fn parse_foreach_loop_list(&mut self) -> ForeachLoopListSyntax {
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        // Parse array name stopping before the final `[vars]`
        let array_name = self.parse_name_with_options(NameOptions::Foreach);
        let open_bracket = self.base.expect(TokenKind::OpenBracket);
        let mut loop_variables = SeparatedSyntaxList::empty();
        if self.base.peek_kind() != TokenKind::CloseBracket {
            loop {
                let kind = self.base.peek_kind();
                if kind == TokenKind::CloseBracket || kind == TokenKind::EndOfFile {
                    break;
                }
                if kind == TokenKind::Comma {
                    loop_variables.push_node(
                        EmptyIdentifierNameSyntax {
                            placeholder: Token::empty(),
                        }
                        .into(),
                    );
                    loop_variables.push_token(self.base.consume());
                    if self.base.peek_kind() == TokenKind::CloseBracket {
                        loop_variables.push_node(
                            EmptyIdentifierNameSyntax {
                                placeholder: Token::empty(),
                            }
                            .into(),
                        );
                        break;
                    }
                    continue;
                }
                let id = self.base.expect(TokenKind::Identifier);
                loop_variables.push_node(IdentifierNameSyntax { identifier: id }.into());
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    loop_variables.push_token(comma);
                    if self.base.peek_kind() == TokenKind::CloseBracket {
                        loop_variables.push_node(
                            EmptyIdentifierNameSyntax {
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
        let close_bracket = self.base.expect(TokenKind::CloseBracket);
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        ForeachLoopListSyntax {
            open_paren,
            array_name: Box::new(array_name),
            open_bracket,
            loop_variables,
            close_bracket,
            close_paren,
        }
    }

    fn parse_foreach_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::ForeachKeyword);
        let loop_list = self.parse_foreach_loop_list();
        let statement = self.parse_statement();
        ForeachLoopStatementSyntax {
            label,
            attributes,
            keyword,
            loop_list: Box::new(loop_list),
            statement: Box::new(statement),
        }
        .into()
    }

    fn parse_loop_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let repeat_or_while = self.base.consume();
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let expr = self.parse_expression();
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let statement = self.parse_statement();
        LoopStatementSyntax {
            label,
            attributes,
            repeat_or_while,
            open_paren,
            expr: Box::new(expr),
            close_paren,
            statement: Box::new(statement),
        }
        .into()
    }

    fn parse_do_while_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let do_keyword = self.base.expect(TokenKind::DoKeyword);
        let statement = self.parse_statement();
        let while_keyword = self.base.expect(TokenKind::WhileKeyword);
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let expr = self.parse_expression();
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let semi = self.base.expect(TokenKind::Semicolon);
        DoWhileStatementSyntax {
            label,
            attributes,
            do_keyword,
            statement: Box::new(statement),
            while_keyword,
            open_paren,
            expr: Box::new(expr),
            close_paren,
            semi,
        }
        .into()
    }

    fn parse_disable_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let disable = self.base.expect(TokenKind::DisableKeyword);
        if self.base.peek_kind() == TokenKind::ForkKeyword {
            let fork = self.base.consume();
            let semi = self.base.expect(TokenKind::Semicolon);
            return DisableForkStatementSyntax {
                label,
                attributes,
                disable,
                fork,
                semi,
            }
            .into();
        }
        let name = self.parse_name();
        let semi = self.base.expect(TokenKind::Semicolon);
        DisableStatementSyntax {
            label,
            attributes,
            disable,
            name: Box::new(name),
            semi,
        }
        .into()
    }

    fn parse_wait_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let wait = self.base.expect(TokenKind::WaitKeyword);
        if self.base.peek_kind() == TokenKind::ForkKeyword {
            let fork = self.base.consume();
            let semi = self.base.expect(TokenKind::Semicolon);
            return WaitForkStatementSyntax {
                label,
                attributes,
                wait,
                fork,
                semi,
            }
            .into();
        }
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let expr = self.parse_expression();
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let statement = self.parse_statement();
        WaitStatementSyntax {
            label,
            attributes,
            wait,
            open_paren,
            expr: Box::new(expr),
            close_paren,
            statement: Box::new(statement),
        }
        .into()
    }

    fn parse_wait_order_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let wait_order = self.base.expect(TokenKind::WaitOrderKeyword);
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let mut names = SeparatedSyntaxList::empty();
        loop {
            if self.base.is_at_end() || self.base.peek_kind() == TokenKind::CloseParenthesis {
                break;
            }
            names.push_node(self.parse_name());
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                names.push_token(comma);
            } else {
                break;
            }
        }
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let action = self.parse_action_block();
        WaitOrderStatementSyntax {
            label,
            attributes,
            wait_order,
            open_paren,
            names,
            close_paren,
            action: Box::new(action),
        }
        .into()
    }

    pub fn parse_action_block(&mut self) -> ActionBlockSyntax {
        if self.base.peek_kind() == TokenKind::ElseKeyword {
            let else_keyword = self.base.consume();
            let clause = self.parse_statement();
            return ActionBlockSyntax {
                statement: None,
                else_clause: Some(Box::new(ElseClauseSyntax {
                    else_keyword,
                    clause: Box::new(clause),
                })),
            };
        }
        let stmt = self.parse_statement();
        let else_clause = if !matches!(stmt, SyntaxNode::EmptyStatement(_))
            && self.base.peek_kind() == TokenKind::ElseKeyword
        {
            let else_keyword = self.base.consume();
            let clause = self.parse_statement();
            Some(Box::new(ElseClauseSyntax {
                else_keyword,
                clause: Box::new(clause),
            }))
        } else {
            None
        };
        ActionBlockSyntax {
            statement: Some(Box::new(stmt)),
            else_clause,
        }
    }

    pub fn parse_assertion_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.consume();
        let next = self.base.peek_kind();

        // Concurrent assertion: `assert property (...)`, `cover sequence (...)`, `restrict property (...)`, `expect (...)`
        if matches!(next, TokenKind::PropertyKeyword | TokenKind::SequenceKeyword)
            || keyword.kind == TokenKind::ExpectKeyword
        {
            let property_or_sequence = if matches!(
                next,
                TokenKind::PropertyKeyword | TokenKind::SequenceKeyword
            ) {
                self.base.consume()
            } else {
                Token::empty()
            };
            let kind = match (keyword.kind, property_or_sequence.kind) {
                (TokenKind::AssertKeyword, _) => SyntaxKind::AssertPropertyStatement,
                (TokenKind::AssumeKeyword, _) => SyntaxKind::AssumePropertyStatement,
                (TokenKind::CoverKeyword, TokenKind::SequenceKeyword) => {
                    SyntaxKind::CoverSequenceStatement
                }
                (TokenKind::CoverKeyword, _) => SyntaxKind::CoverPropertyStatement,
                (TokenKind::RestrictKeyword, _) => SyntaxKind::RestrictPropertyStatement,
                _ => SyntaxKind::ExpectPropertyStatement,
            };
            let open_paren = self.base.expect(TokenKind::OpenParenthesis);
            let property_spec = self.parse_property_spec();
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            let action = self.parse_action_block();
            return ConcurrentAssertionStatementSyntax {
                kind,
                label,
                attributes,
                keyword,
                property_or_sequence,
                open_paren,
                property_spec: Box::new(property_spec),
                close_paren,
                action: Box::new(action),
            }
            .into();
        }

        // Immediate or deferred assertion: `assert [#0 | final] (expr) action`
        let delay = if next == TokenKind::Hash {
            let hash = self.base.consume();
            let zero = self.base.expect(TokenKind::IntegerLiteral);
            Some(Box::new(DeferredAssertionSyntax {
                hash,
                zero,
                final_keyword: Token::empty(),
            }))
        } else if next == TokenKind::FinalKeyword {
            let final_keyword = self.base.consume();
            Some(Box::new(DeferredAssertionSyntax {
                hash: Token::empty(),
                zero: Token::empty(),
                final_keyword,
            }))
        } else {
            None
        };

        let kind = match keyword.kind {
            TokenKind::AssertKeyword => SyntaxKind::ImmediateAssertStatement,
            TokenKind::AssumeKeyword => SyntaxKind::ImmediateAssumeStatement,
            _ => SyntaxKind::ImmediateCoverStatement,
        };
        let expr = self.parse_parenthesized_expression();
        let action = self.parse_action_block();
        ImmediateAssertionStatementSyntax {
            kind,
            label,
            attributes,
            keyword,
            delay,
            expr: Box::new(expr),
            action: Box::new(action),
        }
        .into()
    }

    fn parse_randcase_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let rand_case = self.base.expect(TokenKind::RandCaseKeyword);
        let mut items = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndCaseKeyword {
            let before = self.base.consumed_count();
            let expr = self.parse_expression();
            let colon = self.base.expect(TokenKind::Colon);
            let statement = self.parse_statement();
            items.push(RandCaseItemSyntax {
                expr: Box::new(expr),
                colon,
                statement: Box::new(statement),
            });
            if self.base.consumed_count() == before {
                self.base.skip_token();
            }
        }
        let end_case = self.base.expect(TokenKind::EndCaseKeyword);
        RandCaseStatementSyntax {
            label,
            attributes,
            rand_case,
            items: SyntaxList::new(items),
            end_case,
        }
        .into()
    }

    fn parse_randsequence_statement(
        &mut self,
        label: Option<Box<NamedLabelSyntax>>,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let randsequence = self.base.expect(TokenKind::RandSequenceKeyword);
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let first_production = self.base.consume_if_or_empty(TokenKind::Identifier);
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let mut productions = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndSequenceKeyword {
            let prod_before = self.base.peek().location();
            let data_type = if self.base.peek_kind() != TokenKind::Identifier
                || self.base.peek_kind_at(1) == TokenKind::Identifier
            {
                Some(Box::new(self.parse_data_type(false)))
            } else {
                None
            };
            let name = self.base.expect(TokenKind::Identifier);
            let port_list = if self.base.peek_kind() == TokenKind::OpenParenthesis {
                Some(Box::new(self.parse_function_port_list()))
            } else {
                None
            };
            let colon = self.base.expect(TokenKind::Colon);
            let mut rules = SeparatedSyntaxList::empty();
            while !self.base.is_at_end()
                && !matches!(
                    self.base.peek_kind(),
                    TokenKind::Semicolon | TokenKind::EndSequenceKeyword
                )
            {
                let rand_join = if self.base.peek_kind() == TokenKind::RandKeyword
                    && self.base.peek_kind_at(1) == TokenKind::JoinKeyword
                {
                    let rand = self.base.consume();
                    let join = self.base.consume();
                    let expr = if self.base.peek_kind() == TokenKind::OpenParenthesis {
                        let open_paren = self.base.consume();
                        let expression = self.parse_expression();
                        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                        Some(Box::new(ParenthesizedExpressionSyntax {
                            open_paren,
                            expression: Box::new(expression),
                            close_paren,
                        }))
                    } else {
                        None
                    };
                    Some(Box::new(RandJoinClauseSyntax { rand, join, expr }))
                } else {
                    None
                };
                let mut prods = Vec::new();
                while !self.base.is_at_end()
                    && !matches!(
                        self.base.peek_kind(),
                        TokenKind::Or
                            | TokenKind::Semicolon
                            | TokenKind::ColonEquals
                            | TokenKind::EndSequenceKeyword
                    )
                {
                    let before = self.base.peek().location();
                    let prod = self.parse_rs_prod();
                    prods.push(prod);
                    if self.base.peek().location() == before {
                        self.base.skip_token();
                        break;
                    }
                }
                let weight_clause = if self.base.peek_kind() == TokenKind::ColonEquals {
                    let colon_equal = self.base.consume();
                    let weight = self.parse_rs_weight();
                    let code_block = if self.base.peek_kind() == TokenKind::OpenBrace {
                        Some(Box::new(self.parse_rs_code_block()))
                    } else {
                        None
                    };
                    Some(Box::new(RsWeightClauseSyntax {
                        colon_equal,
                        weight: Box::new(weight),
                        code_block,
                    }))
                } else {
                    None
                };
                rules.push_node(RsRuleSyntax {
                    rand_join,
                    prods: SyntaxList::new(prods),
                    weight_clause,
                });
                if let Some(bar) = self.base.consume_if(TokenKind::Or) {
                    rules.push_token(bar);
                } else {
                    break;
                }
            }
            let semi = self.base.expect(TokenKind::Semicolon);
            productions.push(ProductionSyntax {
                data_type,
                name,
                port_list,
                colon,
                rules,
                semi,
            });
            if self.base.peek().location() == prod_before {
                self.base.skip_token();
            }
        }
        let endsequence = self.base.expect(TokenKind::EndSequenceKeyword);
        RandSequenceStatementSyntax {
            label,
            attributes,
            randsequence,
            open_paren,
            first_production,
            close_paren,
            productions: SyntaxList::new(productions),
            endsequence,
        }
        .into()
    }

    fn parse_rs_prod_item(&mut self) -> RsProdItemSyntax {
        let name = self.base.expect(TokenKind::Identifier);
        let arg_list = if self.base.peek_kind() == TokenKind::OpenParenthesis {
            Some(Box::new(self.parse_argument_list()))
        } else {
            None
        };
        RsProdItemSyntax { name, arg_list }
    }

    fn parse_rs_weight(&mut self) -> SyntaxNode {
        // IEEE 1800 §A.6.12: rs_weight_specification ::= integral_number | ps_identifier | ( expression )
        // Must NOT consume `|` (bitwise OR), which separates rs_rules!
        self.parse_sub_expression(ExprOptions::default(), 8)
    }

    fn parse_rs_prod(&mut self) -> SyntaxNode {
        match self.base.peek_kind() {
            TokenKind::OpenBrace => self.parse_rs_code_block(),
            TokenKind::IfKeyword => {
                let keyword = self.base.consume();
                let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                let condition = self.parse_expression();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                let if_item = self.parse_rs_prod_item();
                let else_clause = if self.base.peek_kind() == TokenKind::ElseKeyword {
                    let ekw = self.base.consume();
                    let item = self.parse_rs_prod_item();
                    Some(Box::new(RsElseClauseSyntax {
                        keyword: ekw,
                        item: Box::new(item),
                    }))
                } else {
                    None
                };
                RsIfElseSyntax {
                    keyword,
                    open_paren,
                    condition: Box::new(condition),
                    close_paren,
                    if_item: Box::new(if_item),
                    else_clause,
                }
                .into()
            }
            TokenKind::RepeatKeyword => {
                let keyword = self.base.consume();
                let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                let expr = self.parse_expression();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                let item = self.parse_rs_prod_item();
                RsRepeatSyntax {
                    keyword,
                    open_paren,
                    expr: Box::new(expr),
                    close_paren,
                    item: Box::new(item),
                }
                .into()
            }
            TokenKind::CaseKeyword => {
                let keyword = self.base.consume();
                let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                let expr = self.parse_expression();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                let mut items = Vec::new();
                while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndCaseKeyword {
                    let before = self.base.peek().location();
                    if self.base.peek_kind() == TokenKind::DefaultKeyword {
                        let default_keyword = self.base.consume();
                        let colon = self.base.consume_if_or_empty(TokenKind::Colon);
                        let item = self.parse_rs_prod_item();
                        let semi = self.base.expect(TokenKind::Semicolon);
                        items.push(
                            DefaultRsCaseItemSyntax {
                                default_keyword,
                                colon,
                                item: Box::new(item),
                                semi,
                            }
                            .into(),
                        );
                    } else {
                        let expressions = self.parse_expression_list(TokenKind::Colon);
                        let colon = self.base.expect(TokenKind::Colon);
                        let item = self.parse_rs_prod_item();
                        let semi = self.base.expect(TokenKind::Semicolon);
                        items.push(
                            StandardRsCaseItemSyntax {
                                expressions,
                                colon,
                                item: Box::new(item),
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
                RsCaseSyntax {
                    keyword,
                    open_paren,
                    expr: Box::new(expr),
                    close_paren,
                    items: SyntaxList::new(items),
                    endcase,
                }
                .into()
            }
            _ => self.parse_rs_prod_item().into(),
        }
    }

    fn parse_rs_code_block(&mut self) -> SyntaxNode {
        let open_brace = self.base.expect(TokenKind::OpenBrace);
        let items = self.parse_block_items(|k| k == TokenKind::CloseBrace);
        let close_brace = self.base.expect(TokenKind::CloseBrace);
        RsCodeBlockSyntax {
            open_brace,
            items,
            close_brace,
        }
        .into()
    }

    // Helper used for `for` / `if` / etc.
    pub fn parse_expression_no_lte(&mut self) -> SyntaxNode {
        let mut opts = ExprOptions::default();
        opts.disallow_less_than_equals = true;
        self.parse_sub_expression(opts, 0)
    }
}
