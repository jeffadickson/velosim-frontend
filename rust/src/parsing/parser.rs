//! SystemVerilog recursive-descent parser: core struct, options, attributes, names,
//! data types, dimensions, strengths, delays, and lookahead disambiguators.
//! Ported from upstream vfe::parsing::Parser.

use crate::diagnostics::DiagCode;
use crate::parsing::lexer_facts::LanguageVersion;
use crate::parsing::parser_base::ParserBase;
use crate::parsing::parser_metadata::ParserMetadata;
use crate::parsing::preprocessor::Preprocessor;
use crate::parsing::token::Token;
use crate::parsing::token_kind::TokenKind;
use crate::syntax::all_syntax::*;
use crate::syntax::syntax_facts::SyntaxFacts;
use crate::syntax::syntax_kind::SyntaxKind;
use crate::syntax::syntax_node::{SeparatedSyntaxList, SyntaxList};

#[derive(Debug, Clone)]
pub struct ParserOptions {
    pub max_recursion_depth: usize,
    pub language_version: LanguageVersion,
}

impl Default for ParserOptions {
    fn default() -> Self {
        Self {
            max_recursion_depth: 1024,
            language_version: LanguageVersion::V1800_2017,
        }
    }
}

#[derive(Debug, Clone, Copy, Default)]
pub struct ExprOptions {
    pub allow_assignment: bool,
    pub allow_min_typ_max: bool,
    pub in_sequence: bool,
    pub disallow_less_than_equals: bool,
    pub in_constraint: bool,
    pub disallow_triple_and: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NameOptions {
    None,
    ExpectingExpression,
    IsType,
    NoClassScope,
    Foreach,
}

pub struct Parser<'a> {
    pub base: ParserBase<'a>,
    pub options: ParserOptions,
    pub meta: ParserMetadata,
    pub in_udp_table: bool,
}

impl<'a> Parser<'a> {
    pub fn new(preprocessor: Preprocessor<'a>, options: ParserOptions) -> Self {
        let max_depth = options.max_recursion_depth;
        Self {
            base: ParserBase::new(preprocessor, max_depth),
            options,
            meta: ParserMetadata::default(),
            in_udp_table: false,
        }
    }

    pub fn parse_compilation_unit(&mut self) -> CompilationUnitSyntax {
        let mut members = Vec::new();
        while !self.base.is_at_end() {
            if let Some(member) = self.parse_member() {
                members.push(member);
            } else {
                // Recovery: skip unexpected token so we never infinite-loop
                let loc = self.base.peek().location();
                self.base.add_diag(DiagCode::ExpectedMember, loc);
                self.base.skip_token();
            }
        }

        let eof = self.base.consume_eof();
        self.meta.eof_token = eof.clone();
        self.meta.default_net_type = self.base.preprocessor().default_net_type;
        self.meta.unconnected_drive = self.base.preprocessor().unconnected_drive;
        self.meta.default_time_scale = self.base.preprocessor().default_time_scale;

        CompilationUnitSyntax {
            members: SyntaxList::new(members),
            end_of_file: eof,
        }
    }

    // --- Attributes: (* attr1 = val, attr2 *) ---

    pub fn parse_attributes(&mut self) -> SyntaxList<AttributeInstanceSyntax> {
        let mut list = Vec::new();
        while self.base.peek_kind() == TokenKind::OpenParenthesis
            && self.base.peek_kind_at(1) == TokenKind::Star
        {
            let open_paren = self.base.consume();
            let open_star = self.base.consume();
            let mut specs = SeparatedSyntaxList::empty();
            loop {
                let kind = self.base.peek_kind();
                if kind == TokenKind::EndOfFile || SyntaxFacts::is_end_of_attribute(kind) {
                    break;
                }
                let name = self.expect_identifier_or_keyword();
                let value = if self.base.peek_kind() == TokenKind::Equals {
                    Some(Box::new(self.parse_equals_value_clause()))
                } else {
                    None
                };
                specs.push_node(AttributeSpecSyntax { name, value });
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    specs.push_token(comma);
                } else {
                    break;
                }
            }
            let close_star = self.base.expect(TokenKind::Star);
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            list.push(AttributeInstanceSyntax {
                open_paren,
                open_star,
                specs,
                close_star,
                close_paren,
            });
        }
        SyntaxList::new(list)
    }

    // --- Common Clauses ---

    pub fn parse_equals_value_clause(&mut self) -> EqualsValueClauseSyntax {
        self.parse_equals_value_clause_ex(false)
    }

    pub fn parse_equals_value_clause_ex(&mut self, allow_min_typ_max: bool) -> EqualsValueClauseSyntax {
        let equals = self.base.expect(TokenKind::Equals);
        let expr = if allow_min_typ_max {
            self.parse_min_typ_max_expression()
        } else {
            self.parse_expression()
        };
        EqualsValueClauseSyntax {
            equals,
            expr: Box::new(expr),
        }
    }

    pub fn parse_named_block_clause(&mut self) -> Option<Box<NamedBlockClauseSyntax>> {
        if self.base.peek_kind() == TokenKind::Colon {
            let colon = self.base.consume();
            let name = if self.base.peek_kind() == TokenKind::NewKeyword {
                self.base.consume()
            } else {
                self.base.expect(TokenKind::Identifier)
            };
            Some(Box::new(NamedBlockClauseSyntax { colon, name }))
        } else {
            None
        }
    }

    pub fn parse_named_label(&mut self) -> Option<Box<NamedLabelSyntax>> {
        if self.base.peek_kind() == TokenKind::Identifier
            && self.base.peek_kind_at(1) == TokenKind::Colon
        {
            let name = self.base.consume();
            let colon = self.base.consume();
            Some(Box::new(NamedLabelSyntax { name, colon }))
        } else {
            None
        }
    }

    pub fn expect_identifier_or_keyword(&mut self) -> Token {
        let kind = self.base.peek_kind();
        if kind == TokenKind::Identifier {
            self.base.consume()
        } else {
            self.base.expect(TokenKind::Identifier)
        }
    }

    pub fn parse_declarator(&mut self) -> DeclaratorSyntax {
        self.parse_declarator_ex(false)
    }

    pub fn parse_declarator_ex(&mut self, allow_min_typ_max: bool) -> DeclaratorSyntax {
        let name = self.base.expect(TokenKind::Identifier);
        let dimensions = self.parse_variable_dimensions();
        let initializer = if self.base.peek_kind() == TokenKind::Equals {
            Some(Box::new(self.parse_equals_value_clause_ex(allow_min_typ_max)))
        } else {
            None
        };
        DeclaratorSyntax {
            name,
            dimensions,
            initializer,
        }
    }

    pub fn parse_declarators(&mut self) -> SeparatedSyntaxList<DeclaratorSyntax> {
        self.parse_declarators_ex(false)
    }

    pub fn parse_declarators_ex(&mut self, allow_min_typ_max: bool) -> SeparatedSyntaxList<DeclaratorSyntax> {
        let mut list = SeparatedSyntaxList::empty();
        loop {
            list.push_node(self.parse_declarator_ex(allow_min_typ_max));
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                list.push_token(comma);
            } else {
                break;
            }
        }
        list
    }

    // --- Dimensions & Selectors ---

    pub fn parse_variable_dimensions(&mut self) -> SyntaxList<VariableDimensionSyntax> {
        let mut dims = Vec::new();
        while self.base.peek_kind() == TokenKind::OpenBracket {
            dims.push(self.parse_variable_dimension());
        }
        SyntaxList::new(dims)
    }

    pub fn parse_variable_dimension(&mut self) -> VariableDimensionSyntax {
        let open_bracket = self.base.expect(TokenKind::OpenBracket);
        let specifier = if self.base.peek_kind() == TokenKind::CloseBracket {
            None
        } else {
            Some(Box::new(self.parse_dimension_specifier()))
        };
        let close_bracket = self.base.expect(TokenKind::CloseBracket);
        VariableDimensionSyntax {
            open_bracket,
            specifier,
            close_bracket,
        }
    }

    pub fn parse_dimension_specifier(&mut self) -> SyntaxNode {
        match self.base.peek_kind() {
            TokenKind::Star => {
                let star = self.base.consume();
                WildcardDimensionSpecifierSyntax { star }.into()
            }
            TokenKind::Dollar if matches!(self.base.peek_kind_at(1), TokenKind::CloseBracket | TokenKind::Colon) => {
                let dollar = self.base.consume();
                let max_size_clause = if self.base.peek_kind() == TokenKind::Colon {
                    let colon = self.base.consume();
                    let expr = self.parse_expression();
                    Some(Box::new(ColonExpressionClauseSyntax {
                        colon,
                        expr: Box::new(expr),
                    }))
                } else {
                    None
                };
                QueueDimensionSpecifierSyntax {
                    dollar,
                    max_size_clause,
                }
                .into()
            }
            _ => {
                // Could be a data type (associative array key like `int [string]`) or range/bit selector
                if self.is_associative_dimension_type() {
                    let dt = self.parse_data_type(false);
                    let sel: SyntaxNode = BitSelectSyntax { expr: Box::new(dt) }.into();
                    RangeDimensionSpecifierSyntax {
                        selector: Box::new(sel),
                    }
                    .into()
                } else {
                    let sel = self.parse_selector();
                    RangeDimensionSpecifierSyntax {
                        selector: Box::new(sel),
                    }
                    .into()
                }
            }
        }
    }

    fn is_associative_dimension_type(&mut self) -> bool {
        let k = self.base.peek_kind();
        if k == TokenKind::Identifier {
            return false; // identifier could be expression or type; parse as expression/name
        }
        SyntaxFacts::is_possible_data_type(k)
            && k != TokenKind::OpenBracket
            && k != TokenKind::UnitSystemName
    }

    pub fn parse_element_select(&mut self) -> ElementSelectSyntax {
        let open_bracket = self.base.expect(TokenKind::OpenBracket);
        let selector = if self.base.peek_kind() == TokenKind::CloseBracket {
            None
        } else {
            Some(Box::new(self.parse_selector()))
        };
        let close_bracket = self.base.expect(TokenKind::CloseBracket);
        ElementSelectSyntax {
            open_bracket,
            selector,
            close_bracket,
        }
    }

    pub fn parse_selector(&mut self) -> SyntaxNode {
        let expr = self.parse_expression();
        let range_kind = match self.base.peek_kind() {
            TokenKind::Colon => Some(SyntaxKind::SimpleRangeSelect),
            TokenKind::PlusColon => Some(SyntaxKind::AscendingRangeSelect),
            TokenKind::MinusColon => Some(SyntaxKind::DescendingRangeSelect),
            _ => None,
        };
        if let Some(kind) = range_kind {
            let range = self.base.consume();
            let right = self.parse_expression();
            RangeSelectSyntax {
                kind,
                left: Box::new(expr),
                range,
                right: Box::new(right),
            }
            .into()
        } else {
            BitSelectSyntax {
                expr: Box::new(expr),
            }
            .into()
        }
    }

    // --- Names ---

    pub fn parse_name(&mut self) -> SyntaxNode {
        self.parse_name_with_options(NameOptions::None)
    }

    pub fn parse_name_with_options(&mut self, opts: NameOptions) -> SyntaxNode {
        let mut left = self.parse_name_primary(opts);

        loop {
            match self.base.peek_kind() {
                TokenKind::DoubleColon => {
                    if opts == NameOptions::NoClassScope {
                        break;
                    }
                    let separator = self.base.consume();
                    let right = self.parse_name_primary(opts);
                    left = ScopedNameSyntax {
                        left: Box::new(left),
                        separator,
                        right: Box::new(right),
                    }
                    .into();
                }
                TokenKind::Dot if opts != NameOptions::IsType => {
                    // Check for `.name` scoped hierarchical reference vs method/member access
                    if opts == NameOptions::ExpectingExpression {
                        break;
                    }
                    let separator = self.base.consume();
                    let right = self.parse_name_primary(opts);
                    left = ScopedNameSyntax {
                        left: Box::new(left),
                        separator,
                        right: Box::new(right),
                    }
                    .into();
                }
                _ => break,
            }
        }

        left
    }

    pub fn parse_name_primary(&mut self, opts: NameOptions) -> SyntaxNode {
        let kind = self.base.peek_kind();
        let kw_kind = SyntaxFacts::get_keyword_name_expression(kind);
        if kw_kind != SyntaxKind::Unknown {
            let keyword = self.base.consume();
            return KeywordNameSyntax {
                kind: kw_kind,
                keyword,
            }
            .into();
        }

        match kind {
            TokenKind::SystemIdentifier => {
                let system_identifier = self.base.consume();
                SystemNameSyntax { system_identifier }.into()
            }
            TokenKind::Identifier => {
                let identifier = self.base.consume();
                if self.base.peek_kind() == TokenKind::Hash
                    && self.base.peek_kind_at(1) == TokenKind::OpenParenthesis
                    && (opts == NameOptions::IsType
                        || self.is_class_specialization_ahead())
                {
                    let parameters = self.parse_parameter_value_assignment();
                    return ClassNameSyntax {
                        identifier,
                        parameters: Box::new(parameters),
                    }
                    .into();
                }
                if opts != NameOptions::IsType
                    && self.base.peek_kind() == TokenKind::OpenBracket
                    && !matches!(
                        self.base.peek_kind_at(1),
                        TokenKind::Star | TokenKind::MinusArrow | TokenKind::Equals
                    )
                    && !(self.base.peek_kind_at(1) == TokenKind::Plus
                        && self.base.peek_kind_at(2) == TokenKind::CloseBracket)
                    && !(opts == NameOptions::Foreach && self.is_final_foreach_bracket())
                {
                    let mut selectors = Vec::new();
                    while self.base.peek_kind() == TokenKind::OpenBracket
                        && !matches!(
                            self.base.peek_kind_at(1),
                            TokenKind::Star | TokenKind::MinusArrow | TokenKind::Equals
                        )
                        && !(self.base.peek_kind_at(1) == TokenKind::Plus
                            && self.base.peek_kind_at(2) == TokenKind::CloseBracket)
                        && !(opts == NameOptions::Foreach && self.is_final_foreach_bracket())
                    {
                        selectors.push(self.parse_element_select());
                    }
                    if !selectors.is_empty() {
                        return IdentifierSelectNameSyntax {
                            identifier,
                            selectors: SyntaxList::new(selectors),
                        }
                        .into();
                    }
                }
                IdentifierNameSyntax { identifier }.into()
            }
            _ => {
                let identifier = self.base.expect(TokenKind::Identifier);
                IdentifierNameSyntax { identifier }.into()
            }
        }
    }

    fn is_class_specialization_ahead(&mut self) -> bool {
        // Peek past `#(...)` to see if followed by `::`
        if self.base.peek_kind() != TokenKind::Hash
            || self.base.peek_kind_at(1) != TokenKind::OpenParenthesis
        {
            return false;
        }
        let mut idx = 2usize;
        let mut depth = 1usize;
        while depth > 0 {
            match self.base.peek_kind_at(idx) {
                TokenKind::EndOfFile => return false,
                TokenKind::OpenParenthesis => depth += 1,
                TokenKind::CloseParenthesis => depth -= 1,
                _ => {}
            }
            idx += 1;
        }
        self.base.peek_kind_at(idx) == TokenKind::DoubleColon
    }

    fn is_final_foreach_bracket(&mut self) -> bool {
        if self.base.peek_kind() != TokenKind::OpenBracket {
            return false;
        }
        let mut idx = 1usize;
        let mut depth = 1usize;
        while depth > 0 {
            match self.base.peek_kind_at(idx) {
                TokenKind::EndOfFile => return false,
                TokenKind::OpenBracket => depth += 1,
                TokenKind::CloseBracket => depth -= 1,
                _ => {}
            }
            idx += 1;
        }
        self.base.peek_kind_at(idx) == TokenKind::CloseParenthesis
    }

    pub fn parse_parameter_value_assignment(&mut self) -> ParameterValueAssignmentSyntax {
        let hash = self.base.expect(TokenKind::Hash);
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
                    continue;
                }
                if kind == TokenKind::Dot {
                    let dot = self.base.consume();
                    let name = self.base.expect(TokenKind::Identifier);
                    let open_p = self.base.expect(TokenKind::OpenParenthesis);
                    let expr = if self.base.peek_kind() == TokenKind::CloseParenthesis {
                        None
                    } else {
                        Some(Box::new(self.parse_param_value_expr()))
                    };
                    let close_p = self.base.expect(TokenKind::CloseParenthesis);
                    parameters.push_node(
                        NamedParamAssignmentSyntax {
                            dot,
                            name,
                            open_paren: open_p,
                            expr,
                            close_paren: close_p,
                        }
                        .into(),
                    );
                } else {
                    let expr = self.parse_param_value_expr();
                    parameters.push_node(
                        OrderedParamAssignmentSyntax {
                            expr: Box::new(expr),
                        }
                        .into(),
                    );
                }

                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    parameters.push_token(comma);
                } else {
                    break;
                }
            }
        }
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        ParameterValueAssignmentSyntax {
            hash,
            open_paren,
            parameters,
            close_paren,
        }
    }

    fn parse_param_value_expr(&mut self) -> SyntaxNode {
        // Parameter assignment can be a data type (e.g., `foo #(logic [7:0])`) or an expression
        if self.is_explicit_data_type_arg() {
            self.parse_data_type(false)
        } else {
            let mut opts = ExprOptions::default();
            opts.allow_min_typ_max = true;
            self.parse_sub_expression(opts, 0)
        }
    }

    fn is_explicit_data_type_arg(&mut self) -> bool {
        let k = self.base.peek_kind();
        if SyntaxFacts::get_integer_type(k) != SyntaxKind::Unknown
            || SyntaxFacts::get_keyword_type(k) != SyntaxKind::Unknown
            || matches!(
                k,
                TokenKind::StructKeyword
                    | TokenKind::UnionKeyword
                    | TokenKind::EnumKeyword
                    | TokenKind::VirtualKeyword
            )
        {
            // Check it's not a cast like `int'(x)`
            return self.base.peek_kind_at(1) != TokenKind::Apostrophe;
        }
        if matches!(
            k,
            TokenKind::Identifier | TokenKind::UnitSystemName | TokenKind::LocalKeyword
        ) {
            if let Some(after) = self.scan_qualified_name(0) {
                if after > 0 && self.base.peek_kind_at(after - 1) == TokenKind::CloseParenthesis {
                    let next = self.base.peek_kind_at(after);
                    if matches!(
                        next,
                        TokenKind::Comma | TokenKind::CloseParenthesis | TokenKind::OpenBracket
                    ) {
                        return true;
                    }
                }
            }
        }
        false
    }

    // --- Data Types ---

    pub fn parse_data_type(&mut self, allow_implicit: bool) -> SyntaxNode {
        let kind = self.base.peek_kind();

        // Integer vector / atom types: bit, logic, reg, byte, shortint, int, longint, integer, time
        let int_kind = SyntaxFacts::get_integer_type(kind);
        if int_kind != SyntaxKind::Unknown {
            let keyword = self.base.consume();
            let signing = self.consume_signing();
            let dimensions = self.parse_variable_dimensions();
            return IntegerTypeSyntax {
                kind: int_kind,
                keyword,
                signing,
                dimensions,
            }
            .into();
        }

        // Keyword types: real, shortreal, realtime, string, chandle, event, void, untyped, property, sequence
        let kw_type = match kind {
            TokenKind::UntypedKeyword => SyntaxKind::Untyped,
            TokenKind::PropertyKeyword => SyntaxKind::PropertyType,
            TokenKind::SequenceKeyword => SyntaxKind::SequenceType,
            _ => SyntaxFacts::get_keyword_type(kind),
        };
        if kw_type != SyntaxKind::Unknown {
            let keyword = self.base.consume();
            return KeywordTypeSyntax {
                kind: kw_type,
                keyword,
            }
            .into();
        }

        match kind {
            TokenKind::StructKeyword | TokenKind::UnionKeyword => self.parse_struct_union_type(),
            TokenKind::EnumKeyword => self.parse_enum_type(),
            TokenKind::VirtualKeyword => self.parse_virtual_interface_type(),
            TokenKind::TypeKeyword => self.parse_type_reference(),
            TokenKind::SignedKeyword | TokenKind::UnsignedKeyword | TokenKind::OpenBracket => {
                let signing = self.consume_signing();
                let dimensions = self.parse_variable_dimensions();
                ImplicitTypeSyntax {
                    signing,
                    dimensions,
                    placeholder: Token::empty(),
                }
                .into()
            }
            TokenKind::Identifier | TokenKind::UnitSystemName | TokenKind::LocalKeyword => {
                let mut name = self.parse_name_with_options(NameOptions::IsType);
                let can_consume_packed_dim = |p: &mut Self| {
                    p.base.peek_kind() == TokenKind::OpenBracket
                        && !matches!(
                            p.base.peek_kind_at(1),
                            TokenKind::Star | TokenKind::MinusArrow | TokenKind::Equals
                        )
                };
                if can_consume_packed_dim(self) {
                    name = match name {
                        SyntaxNode::IdentifierName(id) => {
                            let mut selectors = Vec::new();
                            while can_consume_packed_dim(self) {
                                selectors.push(self.parse_element_select());
                            }
                            IdentifierSelectNameSyntax {
                                identifier: id.identifier,
                                selectors: SyntaxList::new(selectors),
                            }
                            .into()
                        }
                        SyntaxNode::ScopedName(mut sn) => {
                            if let SyntaxNode::IdentifierName(id) = *sn.right {
                                let mut selectors = Vec::new();
                                while can_consume_packed_dim(self) {
                                    selectors.push(self.parse_element_select());
                                }
                                sn.right = Box::new(
                                    IdentifierSelectNameSyntax {
                                        identifier: id.identifier,
                                        selectors: SyntaxList::new(selectors),
                                    }
                                    .into(),
                                );
                            }
                            SyntaxNode::ScopedName(sn)
                        }
                        other => other,
                    };
                }
                NamedTypeSyntax {
                    name: Box::new(name),
                }
                .into()
            }
            _ if allow_implicit => ImplicitTypeSyntax {
                signing: Token::empty(),
                dimensions: SyntaxList::empty(),
                placeholder: Token::empty(),
            }
            .into(),
            _ => {
                let name = self.parse_name_with_options(NameOptions::IsType);
                NamedTypeSyntax {
                    name: Box::new(name),
                }
                .into()
            }
        }
    }

    pub fn consume_signing(&mut self) -> Token {
        match self.base.peek_kind() {
            TokenKind::SignedKeyword | TokenKind::UnsignedKeyword => self.base.consume(),
            _ => Token::empty(),
        }
    }

    fn parse_struct_union_type(&mut self) -> SyntaxNode {
        let keyword = self.base.consume();
        let kind = if keyword.kind == TokenKind::StructKeyword {
            SyntaxKind::StructType
        } else {
            SyntaxKind::UnionType
        };
        let tagged_or_soft = match self.base.peek_kind() {
            TokenKind::TaggedKeyword | TokenKind::SoftKeyword => self.base.consume(),
            _ => Token::empty(),
        };
        let packed = self.base.consume_if_or_empty(TokenKind::PackedKeyword);
        let signing = self.consume_signing();
        let open_brace = self.base.expect(TokenKind::OpenBrace);
        let mut members = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseBrace {
            let before = self.base.consumed_count();
            let attributes = self.parse_attributes();
            let random_qualifier = match self.base.peek_kind() {
                TokenKind::RandKeyword | TokenKind::RandCKeyword => self.base.consume(),
                _ => Token::empty(),
            };
            let data_type = self.parse_data_type(false);
            let declarators = self.parse_declarators();
            let semi = self.base.expect(TokenKind::Semicolon);
            members.push(StructUnionMemberSyntax {
                attributes,
                random_qualifier,
                type_: Box::new(data_type),
                declarators,
                semi,
            });
            if self.base.consumed_count() == before {
                self.base.skip_token();
            }
        }
        let close_brace = self.base.expect(TokenKind::CloseBrace);
        let dimensions = self.parse_variable_dimensions();
        StructUnionTypeSyntax {
            kind,
            keyword,
            tagged_or_soft,
            packed,
            signing,
            open_brace,
            members: SyntaxList::new(members),
            close_brace,
            dimensions,
        }
        .into()
    }

    fn parse_enum_type(&mut self) -> SyntaxNode {
        let keyword = self.base.consume();
        let base_type = if self.base.peek_kind() != TokenKind::OpenBrace {
            Some(Box::new(self.parse_data_type(false)))
        } else {
            None
        };
        let open_brace = self.base.expect(TokenKind::OpenBrace);
        let mut members = SeparatedSyntaxList::empty();
        if self.base.peek_kind() != TokenKind::CloseBrace {
            loop {
                members.push_node(self.parse_declarator());
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    members.push_token(comma);
                    if self.base.peek_kind() == TokenKind::CloseBrace {
                        break;
                    }
                } else {
                    break;
                }
            }
        }
        let close_brace = self.base.expect(TokenKind::CloseBrace);
        let dimensions = self.parse_variable_dimensions();
        EnumTypeSyntax {
            keyword,
            base_type,
            open_brace,
            members,
            close_brace,
            dimensions,
        }
        .into()
    }

    fn parse_virtual_interface_type(&mut self) -> SyntaxNode {
        let virtual_keyword = self.base.expect(TokenKind::VirtualKeyword);
        let interface_keyword = self.base.consume_if_or_empty(TokenKind::InterfaceKeyword);
        let name = self.base.expect(TokenKind::Identifier);
        let parameters = if self.base.peek_kind() == TokenKind::Hash {
            Some(Box::new(self.parse_parameter_value_assignment()))
        } else {
            None
        };
        let modport = if self.base.peek_kind() == TokenKind::Dot {
            let dot = self.base.consume();
            let member = self.base.expect(TokenKind::Identifier);
            Some(Box::new(DotMemberClauseSyntax { dot, member }))
        } else {
            None
        };
        VirtualInterfaceTypeSyntax {
            virtual_keyword,
            interface_keyword,
            name,
            parameters,
            modport,
        }
        .into()
    }

    pub fn parse_type_reference(&mut self) -> SyntaxNode {
        let type_keyword = self.base.expect(TokenKind::TypeKeyword);
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let expr = if self.is_explicit_data_type_arg() {
            self.parse_data_type(false)
        } else {
            self.parse_expression()
        };
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        TypeReferenceSyntax {
            type_keyword,
            open_paren,
            expr: Box::new(expr),
            close_paren,
        }
        .into()
    }

    // --- Strengths & Delays ---

    pub fn parse_drive_strength(&mut self) -> Option<Box<DriveStrengthSyntax>> {
        if self.base.peek_kind() == TokenKind::OpenParenthesis
            && SyntaxFacts::is_drive_strength(self.base.peek_kind_at(1))
            && self.base.peek_kind_at(2) == TokenKind::Comma
        {
            let open_paren = self.base.consume();
            let strength0 = self.base.consume();
            let comma = self.base.consume();
            let strength1 = self.base.consume();
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            Some(Box::new(DriveStrengthSyntax {
                open_paren,
                strength0,
                comma,
                strength1,
                close_paren,
            }))
        } else {
            None
        }
    }

    pub fn parse_net_strength(&mut self) -> Option<Box<SyntaxNode>> {
        if self.base.peek_kind() != TokenKind::OpenParenthesis {
            return None;
        }
        let next = self.base.peek_kind_at(1);
        if SyntaxFacts::is_charge_strength(next) {
            let open_paren = self.base.consume();
            let strength = self.base.consume();
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            return Some(Box::new(
                ChargeStrengthSyntax {
                    open_paren,
                    strength,
                    close_paren,
                }
                .into(),
            ));
        }
        if SyntaxFacts::is_drive_strength(next) {
            if self.base.peek_kind_at(2) == TokenKind::Comma {
                let ds = self.parse_drive_strength()?;
                return Some(Box::new((*ds).into()));
            } else {
                let open_paren = self.base.consume();
                let strength = self.base.consume();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                return Some(Box::new(
                    PullStrengthSyntax {
                        open_paren,
                        strength,
                        close_paren,
                    }
                    .into(),
                ));
            }
        }
        None
    }

    pub fn parse_delay3(&mut self) -> Option<Box<SyntaxNode>> {
        if self.base.peek_kind() != TokenKind::Hash {
            return None;
        }
        let hash = self.base.consume();
        if self.base.peek_kind() == TokenKind::OneStep {
            let one_step = self.base.consume();
            return Some(Box::new(
                OneStepDelaySyntax { hash, one_step }.into(),
            ));
        }
        if self.base.peek_kind() == TokenKind::OpenParenthesis {
            let open_paren = self.base.consume();
            let mut opts = ExprOptions::default();
            opts.allow_min_typ_max = true;
            let delay1 = self.parse_sub_expression(opts, 0);
            if self.base.peek_kind() == TokenKind::Comma {
                let comma1 = self.base.consume();
                let delay2 = Some(Box::new(self.parse_sub_expression(opts, 0)));
                let (comma2, delay3) = if self.base.peek_kind() == TokenKind::Comma {
                    let c2 = self.base.consume();
                    let d3 = self.parse_sub_expression(opts, 0);
                    (c2, Some(Box::new(d3)))
                } else {
                    (Token::empty(), None)
                };
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                return Some(Box::new(
                    Delay3Syntax {
                        hash,
                        open_paren,
                        delay1: Box::new(delay1),
                        comma1,
                        delay2,
                        comma2,
                        delay3,
                        close_paren,
                    }
                    .into(),
                ));
            }
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            let paren: SyntaxNode = ParenthesizedExpressionSyntax {
                open_paren,
                expression: Box::new(delay1),
                close_paren,
            }
            .into();
            return Some(Box::new(
                DelaySyntax {
                    kind: SyntaxKind::DelayControl,
                    hash,
                    delay_value: Box::new(paren),
                }
                .into(),
            ));
        }
        let delay_value = self.parse_delay_value();
        Some(Box::new(
            DelaySyntax {
                kind: SyntaxKind::DelayControl,
                hash,
                delay_value: Box::new(delay_value),
            }
            .into(),
        ))
    }

    pub fn parse_delay_value(&mut self) -> SyntaxNode {
        match self.base.peek_kind() {
            TokenKind::IntegerLiteral
            | TokenKind::RealLiteral
            | TokenKind::TimeLiteral
            | TokenKind::UnbasedUnsizedLiteral => {
                let lit = self.base.consume();
                let kind = SyntaxFacts::get_literal_expression(lit.kind);
                LiteralExpressionSyntax { kind, literal: lit }.into()
            }
            TokenKind::OneStep => {
                let lit = self.base.consume();
                LiteralExpressionSyntax {
                    kind: SyntaxKind::TimeLiteralExpression,
                    literal: lit,
                }
                .into()
            }
            TokenKind::OpenParenthesis => {
                let open_paren = self.base.consume();
                let mut opts = ExprOptions::default();
                opts.allow_min_typ_max = true;
                let expr = self.parse_sub_expression(opts, 0);
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                ParenthesizedExpressionSyntax {
                    open_paren,
                    expression: Box::new(expr),
                    close_paren,
                }
                .into()
            }
            _ => self.parse_name(),
        }
    }

    // --- Lookahead Disambiguators ---

    /// Scans past a qualified name (`foo::bar#(x)::baz`) starting at `idx`.
    /// Returns the index after the name, or `None` if not a valid name start.
    pub fn scan_qualified_name(&mut self, mut idx: usize) -> Option<usize> {
        let k = self.base.peek_kind_at(idx);
        if !matches!(
            k,
            TokenKind::Identifier | TokenKind::UnitSystemName | TokenKind::LocalKeyword
        ) {
            return None;
        }
        idx += 1;
        loop {
            if self.base.peek_kind_at(idx) == TokenKind::Hash
                && self.base.peek_kind_at(idx + 1) == TokenKind::OpenParenthesis
            {
                idx = self.scan_balanced_parens(idx + 1)?;
            }
            if self.base.peek_kind_at(idx) == TokenKind::DoubleColon {
                idx += 1;
                if self.base.peek_kind_at(idx) != TokenKind::Identifier {
                    return None;
                }
                idx += 1;
            } else {
                break;
            }
        }
        Some(idx)
    }

    /// Scans past `(...)` starting at `idx` where `peek_kind_at(idx) == OpenParenthesis`.
    pub fn scan_balanced_parens(&mut self, mut idx: usize) -> Option<usize> {
        if self.base.peek_kind_at(idx) != TokenKind::OpenParenthesis {
            return None;
        }
        idx += 1;
        let mut depth = 1usize;
        while depth > 0 {
            match self.base.peek_kind_at(idx) {
                TokenKind::EndOfFile => return None,
                TokenKind::OpenParenthesis => depth += 1,
                TokenKind::CloseParenthesis => depth -= 1,
                _ => {}
            }
            idx += 1;
        }
        Some(idx)
    }

    /// Scans past `[...]` dimensions starting at `idx`.
    pub fn scan_dimensions(&mut self, mut idx: usize) -> usize {
        while self.base.peek_kind_at(idx) == TokenKind::OpenBracket {
            idx += 1;
            let mut depth = 1usize;
            while depth > 0 {
                match self.base.peek_kind_at(idx) {
                    TokenKind::EndOfFile => return idx,
                    TokenKind::OpenBracket => depth += 1,
                    TokenKind::CloseBracket => depth -= 1,
                    _ => {}
                }
                idx += 1;
            }
        }
        idx
    }

    /// Returns true if the tokens ahead form a hierarchy/module instantiation
    /// (`mod_name [#(...)] inst_name [dims] (...)`) rather than a variable declaration.
    pub fn is_hierarchy_instantiation(&mut self, start_idx: usize) -> bool {
        let mut idx = start_idx;
        if self.base.peek_kind_at(idx) != TokenKind::Identifier {
            return false;
        }
        idx += 1;

        // Optional `#(...)` or `#val` parameter value assignment
        if self.base.peek_kind_at(idx) == TokenKind::Hash {
            let after_hash = self.base.peek_kind_at(idx + 1);
            if after_hash == TokenKind::OpenParenthesis {
                let Some(after_params) = self.scan_balanced_parens(idx + 1) else {
                    return false;
                };
                idx = after_params;
                // If followed by `::`, it's a parameterized class type, NOT a module instantiation!
                if self.base.peek_kind_at(idx) == TokenKind::DoubleColon {
                    return false;
                }
            } else if matches!(
                after_hash,
                TokenKind::IntegerLiteral
                    | TokenKind::RealLiteral
                    | TokenKind::TimeLiteral
                    | TokenKind::Identifier
            ) {
                idx += 2;
            } else {
                return false;
            }
        }

        // Instance name + optional dimensions + `(`
        if self.base.peek_kind_at(idx) != TokenKind::Identifier {
            return false;
        }
        idx += 1;
        idx = self.scan_dimensions(idx);
        self.base.peek_kind_at(idx) == TokenKind::OpenParenthesis
    }

    pub fn is_scoped_checker_instantiation(&mut self, start_idx: usize) -> bool {
        let k = self.base.peek_kind_at(start_idx);
        if !matches!(k, TokenKind::Identifier | TokenKind::UnitSystemName) {
            return false;
        }
        let Some(after_q) = self.scan_qualified_name(start_idx) else {
            return false;
        };
        // Must have at least one '::' scope separator
        let mut has_scope = false;
        for i in start_idx..after_q {
            if self.base.peek_kind_at(i) == TokenKind::DoubleColon {
                has_scope = true;
                break;
            }
        }
        if !has_scope {
            return false;
        }
        let mut idx = after_q;
        if self.base.peek_kind_at(idx) == TokenKind::Hash
            && self.base.peek_kind_at(idx + 1) == TokenKind::OpenParenthesis
        {
            let Some(after_p) = self.scan_balanced_parens(idx + 1) else {
                return false;
            };
            idx = after_p;
        }
        if self.base.peek_kind_at(idx) != TokenKind::Identifier {
            return false;
        }
        idx = self.scan_dimensions(idx + 1);
        self.base.peek_kind_at(idx) == TokenKind::OpenParenthesis
    }

    /// Returns true if the tokens ahead form a variable declaration inside a statement block
    /// or module (e.g., `my_type_t x = 1;`, `pkg::my_t x;`, `int x;`, `const logic a = 0;`).
    pub fn is_variable_declaration(&mut self) -> bool {
        let mut idx = 0usize;
        // Skip optional declaration modifiers
        while SyntaxFacts::is_declaration_modifier(self.base.peek_kind_at(idx)) {
            if self.base.peek_kind_at(idx) == TokenKind::VarKeyword {
                return true;
            }
            idx += 1;
        }

        let k = self.base.peek_kind_at(idx);
        // Explicit built-in data type keyword
        if SyntaxFacts::get_integer_type(k) != SyntaxKind::Unknown
            || SyntaxFacts::get_keyword_type(k) != SyntaxKind::Unknown
            || matches!(
                k,
                TokenKind::StructKeyword
                    | TokenKind::UnionKeyword
                    | TokenKind::EnumKeyword
                    | TokenKind::VirtualKeyword
            )
        {
            // Make sure it's not `void'(...)` or `int'(...)` cast statement
            if self.base.peek_kind_at(idx + 1) == TokenKind::Apostrophe {
                return false;
            }
            return true;
        }

        if k == TokenKind::TypeKeyword && self.base.peek_kind_at(idx + 1) == TokenKind::OpenParenthesis
        {
            if let Some(after) = self.scan_balanced_parens(idx + 1) {
                return self.base.peek_kind_at(after) == TokenKind::Identifier;
            }
            return false;
        }

        // User-defined type name: `foo_t bar;`, `foo_t [1:0] bar;`, or `pkg::foo_t #(8) bar = ...;`
        if matches!(k, TokenKind::Identifier | TokenKind::UnitSystemName) {
            let Some(after_name_only) = self.scan_qualified_name(idx) else {
                return false;
            };
            let after_type = self.scan_dimensions(after_name_only);
            // After type name (and optional packed dimensions), must be an identifier (variable name), NOT `(` or `=` or `.`
            if self.base.peek_kind_at(after_type) == TokenKind::Identifier {
                // Distinguish from module instantiation (`mod inst (...)`)!
                if idx == 0 && self.is_hierarchy_instantiation(0) {
                    return false;
                }
                let after_name = self.scan_dimensions(after_type + 1);
                let next = self.base.peek_kind_at(after_name);
                return matches!(
                    next,
                    TokenKind::Semicolon | TokenKind::Comma | TokenKind::Equals
                );
            }
        }

        false
    }
}
