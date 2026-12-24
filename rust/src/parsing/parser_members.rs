//! SystemVerilog module, interface, program, package, class, function, task,
//! declaration, generate, instantiation, constraint, covergroup, assertion, and config parser.
//! Ported from upstream vfe::parsing::Parser (Parser_members.cpp).

use crate::diagnostics::DiagCode;
use crate::parsing::parser::{ExprOptions, NameOptions, Parser};
use crate::parsing::token::Token;
use crate::parsing::token_kind::TokenKind;
use crate::syntax::all_syntax::*;
use crate::syntax::syntax_facts::SyntaxFacts;
use crate::syntax::syntax_kind::SyntaxKind;
use crate::syntax::syntax_node::{SeparatedSyntaxList, SyntaxList, SyntaxNodeLike};

impl<'a> Parser<'a> {
    pub fn parse_member(&mut self) -> Option<SyntaxNode> {
        if !self.base.enter_recursion() {
            return None;
        }
        let attributes = self.parse_attributes();
        let mut result = self.parse_member_inner(attributes.clone());
        if result.is_none() && !attributes.is_empty() {
            let loc = self.base.peek().location();
            self.base.add_diag(DiagCode::ExpectedMember, loc);
            result = Some(
                EmptyMemberSyntax {
                    attributes,
                    qualifiers: Vec::new(),
                    semi: Token::new_missing(TokenKind::Semicolon, loc),
                }
                .into(),
            );
        }
        self.base.leave_recursion();
        result
    }

    fn parse_member_inner(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> Option<SyntaxNode> {
        let kind = self.base.peek_kind();
        if kind == TokenKind::EndOfFile || SyntaxFacts::is_end_keyword(kind) {
            return None;
        }

        match kind {
            TokenKind::Semicolon => {
                let semi = self.base.consume();
                Some(
                    EmptyMemberSyntax {
                        attributes,
                        qualifiers: Vec::new(),
                        semi,
                    }
                    .into(),
                )
            }
            TokenKind::ModuleKeyword
            | TokenKind::MacromoduleKeyword
            | TokenKind::InterfaceKeyword
            | TokenKind::ProgramKeyword
            | TokenKind::PackageKeyword => {
                // Distinguish `interface class ...` from `interface foo ...`
                if kind == TokenKind::InterfaceKeyword
                    && self.base.peek_kind_at(1) == TokenKind::ClassKeyword
                {
                    return Some(self.parse_class_declaration(attributes));
                }
                if kind == TokenKind::ProgramKeyword
                    && self.base.peek_kind_at(1) == TokenKind::Semicolon
                {
                    return Some(self.parse_anonymous_program(attributes));
                }
                Some(self.parse_module_declaration(attributes))
            }
            TokenKind::ClassKeyword => Some(self.parse_class_declaration(attributes)),
            TokenKind::VirtualKeyword
                if self.base.peek_kind_at(1) == TokenKind::ClassKeyword =>
            {
                Some(self.parse_class_declaration(attributes))
            }
            TokenKind::FunctionKeyword | TokenKind::TaskKeyword => {
                Some(self.parse_function_declaration(attributes))
            }
            TokenKind::ParameterKeyword | TokenKind::LocalParamKeyword => {
                Some(self.parse_parameter_declaration_statement(attributes))
            }
            TokenKind::SpecParamKeyword => Some(self.parse_specparam_declaration(attributes)),
            TokenKind::DefParamKeyword => Some(self.parse_defparam(attributes)),
            TokenKind::TypedefKeyword => Some(self.parse_typedef_declaration(attributes)),
            TokenKind::NetTypeKeyword => Some(self.parse_nettype_declaration(attributes)),
            TokenKind::ImportKeyword => {
                if self.base.peek_kind_at(1) == TokenKind::StringLiteral {
                    Some(self.parse_dpi_import(attributes))
                } else {
                    Some(self.parse_package_import_declaration(attributes))
                }
            }
            TokenKind::ExportKeyword => {
                if self.base.peek_kind_at(1) == TokenKind::StringLiteral {
                    Some(self.parse_dpi_export(attributes))
                } else {
                    Some(self.parse_package_export_declaration(attributes))
                }
            }
            TokenKind::AssignKeyword => Some(self.parse_continuous_assign(attributes)),
            TokenKind::AliasKeyword => Some(self.parse_net_alias(attributes)),
            TokenKind::InitialKeyword
            | TokenKind::FinalKeyword
            | TokenKind::AlwaysKeyword
            | TokenKind::AlwaysCombKeyword
            | TokenKind::AlwaysFFKeyword
            | TokenKind::AlwaysLatchKeyword => Some(self.parse_procedural_block(attributes)),
            TokenKind::GenVarKeyword => Some(self.parse_genvar_declaration(attributes)),
            TokenKind::GenerateKeyword => Some(self.parse_generate_region(attributes)),
            TokenKind::ForKeyword => Some(self.parse_loop_generate(attributes)),
            TokenKind::IfKeyword => Some(self.parse_if_generate(attributes)),
            TokenKind::CaseKeyword => Some(self.parse_case_generate(attributes)),
            TokenKind::BeginKeyword => Some(self.parse_generate_block(attributes, None)),
            TokenKind::TimeUnitKeyword | TokenKind::TimePrecisionKeyword => {
                Some(self.parse_timeunits_declaration(attributes))
            }
            TokenKind::ModPortKeyword => Some(self.parse_modport_declaration(attributes)),
            TokenKind::ClockingKeyword | TokenKind::GlobalKeyword => {
                Some(self.parse_clocking_declaration(attributes))
            }
            TokenKind::DefaultKeyword => {
                let next = self.base.peek_kind_at(1);
                if next == TokenKind::ClockingKeyword {
                    if self.base.peek_kind_at(2) == TokenKind::Identifier
                        && self.base.peek_kind_at(3) == TokenKind::Semicolon
                    {
                        let default_keyword = self.base.consume();
                        let clocking = self.base.consume();
                        let name = self.base.consume();
                        let semi = self.base.consume();
                        return Some(
                            DefaultClockingReferenceSyntax {
                                attributes,
                                default_keyword,
                                clocking,
                                name,
                                semi,
                            }
                            .into(),
                        );
                    }
                    return Some(self.parse_clocking_declaration(attributes));
                }
                if next == TokenKind::DisableKeyword {
                    let default_keyword = self.base.consume();
                    let disable_keyword = self.base.consume();
                    let iff_keyword = self.base.expect(TokenKind::IffKeyword);
                    let expr = self.parse_expression();
                    let semi = self.base.expect(TokenKind::Semicolon);
                    return Some(
                        DefaultDisableDeclarationSyntax {
                            attributes,
                            default_keyword,
                            disable_keyword,
                            iff_keyword,
                            expr: Box::new(expr),
                            semi,
                        }
                        .into(),
                    );
                }
                None
            }
            TokenKind::CoverGroupKeyword => Some(self.parse_covergroup_declaration(attributes)),
            TokenKind::PropertyKeyword => Some(self.parse_property_declaration(attributes)),
            TokenKind::SequenceKeyword => Some(self.parse_sequence_declaration(attributes)),
            TokenKind::CheckerKeyword => Some(self.parse_checker_declaration(attributes)),
            TokenKind::LetKeyword => Some(self.parse_let_declaration(attributes)),
            TokenKind::ConstraintKeyword => Some(self.parse_constraint_declaration(attributes, Vec::new())),
            TokenKind::BindKeyword => Some(self.parse_bind_directive(attributes)),
            TokenKind::SpecifyKeyword => Some(self.parse_specify_block(attributes)),
            TokenKind::PrimitiveKeyword => Some(self.parse_udp_declaration(attributes)),
            TokenKind::ConfigKeyword => Some(self.parse_config_declaration(attributes)),
            TokenKind::ExternKeyword => Some(self.parse_extern_member(attributes)),
            TokenKind::AssertKeyword
            | TokenKind::AssumeKeyword
            | TokenKind::CoverKeyword
            | TokenKind::RestrictKeyword
            | TokenKind::ExpectKeyword => Some(self.parse_assertion_member(attributes, None)),
            TokenKind::SystemIdentifier => Some(self.parse_elab_system_task(attributes)),
            k if SyntaxFacts::is_port_direction(k) => {
                Some(self.parse_port_declaration(attributes))
            }
            k if SyntaxFacts::is_net_type(k) => Some(self.parse_net_declaration(attributes)),
            k if SyntaxFacts::is_gate_type(k) => {
                Some(self.parse_primitive_instantiation(attributes))
            }
            // Labeled generate block or labeled assertion member: `label: begin ...` or `label: assert ...`
            TokenKind::Identifier
                if self.base.peek_kind_at(1) == TokenKind::Colon
                    && matches!(
                        self.base.peek_kind_at(2),
                        TokenKind::BeginKeyword
                            | TokenKind::AssertKeyword
                            | TokenKind::AssumeKeyword
                            | TokenKind::CoverKeyword
                            | TokenKind::RestrictKeyword
                            | TokenKind::ExpectKeyword
                    ) =>
            {
                let label = self.parse_named_label();
                match self.base.peek_kind() {
                    TokenKind::BeginKeyword => Some(self.parse_generate_block(attributes, label)),
                    TokenKind::AssertKeyword
                    | TokenKind::AssumeKeyword
                    | TokenKind::CoverKeyword
                    | TokenKind::RestrictKeyword
                    | TokenKind::ExpectKeyword => Some(self.parse_assertion_member(attributes, label)),
                    _ => {
                        // Labeled generate `for`/`if`/`case`
                        self.parse_member_inner(attributes)
                    }
                }
            }
            // Static constraint declaration outside class: `static constraint cls::c { ... }`
            TokenKind::StaticKeyword if self.base.peek_kind_at(1) == TokenKind::ConstraintKeyword => {
                let q = self.base.consume();
                Some(self.parse_constraint_declaration(attributes, vec![q]))
            }
            _ => {
                if self.is_hierarchy_instantiation(0) {
                    return Some(self.parse_hierarchy_instantiation(attributes));
                }
                if self.is_scoped_checker_instantiation(0) {
                    return Some(self.parse_checker_instantiation(attributes).into());
                }
                if kind == TokenKind::Identifier
                    && self.base.peek_kind_at(1) == TokenKind::OpenParenthesis
                    && SyntaxFacts::is_drive_strength(self.base.peek_kind_at(2))
                    && self.base.peek_kind_at(3) == TokenKind::Comma
                {
                    return Some(self.parse_primitive_instantiation(attributes));
                }
                if kind == TokenKind::Identifier
                    && self.base.peek_kind_at(1) == TokenKind::Dot
                    && self.base.peek_kind_at(2) == TokenKind::Identifier
                    && self.base.peek_kind_at(3) == TokenKind::Identifier
                {
                    return Some(self.parse_port_declaration(attributes));
                }
                if self.is_variable_declaration() {
                    return Some(self.parse_data_declaration(attributes));
                }
                // User-defined nettype with delay: `my_net #5 a, b;`
                if kind == TokenKind::Identifier && self.base.peek_kind_at(1) == TokenKind::Hash {
                    let net_type = self.base.consume();
                    if let Some(delay) = self.parse_delay3() {
                        let declarators = self.parse_declarators();
                        let semi = self.base.expect(TokenKind::Semicolon);
                        return Some(
                            UserDefinedNetDeclarationSyntax {
                                attributes,
                                net_type,
                                delay,
                                declarators,
                                semi,
                            }
                            .into(),
                        );
                    }
                }
                None
            }
        }
    }

    // --- Modules, Interfaces, Programs, Packages ---

    fn parse_module_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let start_kw = self.base.peek_kind();
        let decl_kind = SyntaxFacts::get_module_declaration_kind(start_kw);
        let end_kind = SyntaxFacts::get_module_end_kind(start_kw);

        let header = self.parse_module_header();
        let name_str = header.name.value_text().to_string();
        if decl_kind == SyntaxKind::PackageDeclaration {
            self.meta.package_names.push(name_str);
        } else {
            self.meta.module_names.push(name_str);
        }

        let mut members = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != end_kind {
            if let Some(m) = self.parse_member() {
                members.push(m);
            } else {
                let loc = self.base.peek().location();
                self.base.add_diag(DiagCode::ExpectedMember, loc);
                self.base.skip_token();
            }
        }

        let endmodule = self.base.expect(end_kind);
        let block_name = self.parse_named_block_clause();

        ModuleDeclarationSyntax {
            kind: decl_kind,
            attributes,
            header: Box::new(header),
            members: SyntaxList::new(members),
            endmodule,
            block_name,
        }
        .into()
    }

    pub fn parse_module_header(&mut self) -> ModuleHeaderSyntax {
        let module_keyword = self.base.consume();
        let kind = SyntaxFacts::get_module_header_kind(module_keyword.kind);
        let lifetime = if SyntaxFacts::is_lifetime_modifier(self.base.peek_kind()) {
            self.base.consume()
        } else {
            Token::empty()
        };
        let name = self.base.expect(TokenKind::Identifier);

        let mut imports = Vec::new();
        while self.base.peek_kind() == TokenKind::ImportKeyword {
            if let SyntaxNode::PackageImportDeclaration(imp) =
                self.parse_package_import_declaration(SyntaxList::empty())
            {
                imports.push(*imp);
            }
        }

        let parameters = if self.base.peek_kind() == TokenKind::Hash {
            Some(Box::new(self.parse_parameter_port_list()))
        } else {
            None
        };

        let ports = if self.base.peek_kind() == TokenKind::OpenParenthesis {
            Some(Box::new(self.parse_port_list()))
        } else {
            None
        };

        let semi = self.base.expect(TokenKind::Semicolon);
        ModuleHeaderSyntax {
            kind,
            module_keyword,
            lifetime,
            name,
            imports: SyntaxList::new(imports),
            parameters,
            ports,
            semi,
        }
    }

    pub fn parse_parameter_port_list(&mut self) -> ParameterPortListSyntax {
        let hash = self.base.expect(TokenKind::Hash);
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let mut declarations = SeparatedSyntaxList::empty();
        let mut in_type_param = false;
        if self.base.peek_kind() != TokenKind::CloseParenthesis {
            loop {
                if self.base.is_at_end() || self.base.peek_kind() == TokenKind::CloseParenthesis {
                    break;
                }
                let param = self.parse_parameter_declaration(true, &mut in_type_param);
                declarations.push_node(param);
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    declarations.push_token(comma);
                } else {
                    break;
                }
            }
        }
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        ParameterPortListSyntax {
            hash,
            open_paren,
            declarations,
            close_paren,
        }
    }

    fn parse_port_list(&mut self) -> SyntaxNode {
        // Wildcard port list `(.*)`
        if self.base.peek_kind_at(1) == TokenKind::Dot
            && self.base.peek_kind_at(2) == TokenKind::Star
            && self.base.peek_kind_at(3) == TokenKind::CloseParenthesis
        {
            let open_paren = self.base.consume();
            let dot = self.base.consume();
            let star = self.base.consume();
            let close_paren = self.base.consume();
            return WildcardPortListSyntax {
                open_paren,
                dot,
                star,
                close_paren,
            }
            .into();
        }

        // Empty port list `()` -> AnsiPortList
        if self.base.peek_kind_at(1) == TokenKind::CloseParenthesis {
            let open_paren = self.base.consume();
            let close_paren = self.base.consume();
            return AnsiPortListSyntax {
                open_paren,
                ports: SeparatedSyntaxList::empty(),
                close_paren,
            }
            .into();
        }

        if self.is_ansi_port_list() {
            self.parse_ansi_port_list().into()
        } else {
            self.parse_non_ansi_port_list()
        }
    }

    fn is_ansi_port_list(&mut self) -> bool {
        let mut idx = 1usize;
        // Skip attributes `(* ... *)`
        while self.base.peek_kind_at(idx) == TokenKind::OpenParenthesis
            && self.base.peek_kind_at(idx + 1) == TokenKind::Star
        {
            let Some(after) = self.scan_balanced_parens(idx) else {
                break;
            };
            idx = after;
        }
        let k = self.base.peek_kind_at(idx);
        if SyntaxFacts::is_port_direction(k)
            || SyntaxFacts::is_net_type(k)
            || matches!(
                k,
                TokenKind::VarKeyword | TokenKind::InterfaceKeyword | TokenKind::ConstKeyword
            )
            || SyntaxFacts::get_integer_type(k) != SyntaxKind::Unknown
            || SyntaxFacts::get_keyword_type(k) != SyntaxKind::Unknown
            || matches!(
                k,
                TokenKind::StructKeyword | TokenKind::UnionKeyword | TokenKind::EnumKeyword
            )
        {
            return true;
        }

        // Check `intf.modport name` or `type_name name` or `pkg::type_name name`
        if matches!(k, TokenKind::Identifier | TokenKind::UnitSystemName) {
            if let Some(after_q) = self.scan_qualified_name(idx) {
                let next = self.base.peek_kind_at(after_q);
                // `my_if.master bus` -> ANSI interface port
                if next == TokenKind::Dot && self.base.peek_kind_at(after_q + 1) == TokenKind::Identifier
                    && self.base.peek_kind_at(after_q + 2) == TokenKind::Identifier
                {
                    return true;
                }
                // `my_type_t port_name` or `my_if port_name` -> ANSI port
                if next == TokenKind::Identifier {
                    return true;
                }
            }
        }
        false
    }

    pub fn parse_ansi_port_list(&mut self) -> AnsiPortListSyntax {
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let mut ports = SeparatedSyntaxList::empty();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseParenthesis {
            let attributes = self.parse_attributes();
            let port = self.parse_ansi_port(attributes);
            ports.push_node(port);
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                ports.push_token(comma);
                if self.base.peek_kind() == TokenKind::CloseParenthesis {
                    break;
                }
            } else {
                break;
            }
        }
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        AnsiPortListSyntax {
            open_paren,
            ports,
            close_paren,
        }
    }

    fn parse_ansi_port(&mut self, attributes: SyntaxList<AttributeInstanceSyntax>) -> SyntaxNode {
        // Explicit ANSI port: `[dir] .name(expr)`
        let dir_ahead = if SyntaxFacts::is_port_direction(self.base.peek_kind()) {
            self.base.peek_kind_at(1) == TokenKind::Dot
        } else {
            self.base.peek_kind() == TokenKind::Dot
        };
        if dir_ahead {
            let direction = if SyntaxFacts::is_port_direction(self.base.peek_kind()) {
                self.base.consume()
            } else {
                Token::empty()
            };
            let dot = self.base.expect(TokenKind::Dot);
            let name = self.base.expect(TokenKind::Identifier);
            let open_paren = self.base.expect(TokenKind::OpenParenthesis);
            let expr = if self.base.peek_kind() == TokenKind::CloseParenthesis {
                None
            } else {
                Some(Box::new(self.parse_expression()))
            };
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            return ExplicitAnsiPortSyntax {
                attributes,
                direction,
                dot,
                name,
                open_paren,
                expr,
                close_paren,
            }
            .into();
        }

        let header = self.parse_port_header(true);
        let declarator = self.parse_declarator();
        ImplicitAnsiPortSyntax {
            attributes,
            header: Box::new(header),
            declarator: Box::new(declarator),
        }
        .into()
    }

    fn parse_port_header(&mut self, _is_ansi: bool) -> SyntaxNode {
        let k = self.base.peek_kind();

        // Interface port header: `interface[.modport]` or `my_if.modport` or `my_if` (before ident)
        if k == TokenKind::InterfaceKeyword {
            let name_or_keyword = self.base.consume();
            let modport = self.parse_dot_member_clause();
            return InterfacePortHeaderSyntax {
                name_or_keyword,
                modport,
            }
            .into();
        }
        if k == TokenKind::Identifier
            && self.base.peek_kind_at(1) == TokenKind::Dot
            && self.base.peek_kind_at(2) == TokenKind::Identifier
        {
            let name_or_keyword = self.base.consume();
            let modport = self.parse_dot_member_clause();
            return InterfacePortHeaderSyntax {
                name_or_keyword,
                modport,
            }
            .into();
        }

        let const_keyword = self.base.consume_if_or_empty(TokenKind::ConstKeyword);
        let direction = if SyntaxFacts::is_port_direction(self.base.peek_kind()) {
            self.base.consume()
        } else {
            Token::empty()
        };

        // `var` or `ref` -> VariablePortHeader
        if direction.kind == TokenKind::RefKeyword
            || self.base.peek_kind() == TokenKind::VarKeyword
            || !const_keyword.is_empty()
        {
            let static_keyword = self.base.consume_if_or_empty(TokenKind::StaticKeyword);
            let var_keyword = self.base.consume_if_or_empty(TokenKind::VarKeyword);
            let data_type = self.parse_port_data_type();
            return VariablePortHeaderSyntax {
                const_keyword,
                direction,
                static_keyword,
                var_keyword,
                data_type: Box::new(data_type),
            }
            .into();
        }

        // Net type keyword -> NetPortHeader
        if SyntaxFacts::is_net_type(self.base.peek_kind()) {
            let net_type = self.base.consume();
            let data_type = self.parse_port_data_type();
            return NetPortHeaderSyntax {
                direction,
                net_type,
                data_type: Box::new(data_type),
            }
            .into();
        }

        // Check if followed by explicit data type or just the port name (`input a`)
        let data_type = self.parse_port_data_type();
        // If `logic`/`reg`/etc. without nettype, Slang uses VariablePortHeader or NetPortHeader;
        // specifically: if direction is empty and data_type is ImplicitType, it's VariablePortHeader
        if !direction.is_empty() && matches!(data_type, SyntaxNode::ImplicitType(_)) {
            VariablePortHeaderSyntax {
                const_keyword,
                direction,
                static_keyword: Token::empty(),
                var_keyword: Token::empty(),
                data_type: Box::new(data_type),
            }
            .into()
        } else {
            VariablePortHeaderSyntax {
                const_keyword,
                direction,
                static_keyword: Token::empty(),
                var_keyword: Token::empty(),
                data_type: Box::new(data_type),
            }
            .into()
        }
    }

    fn parse_port_data_type(&mut self) -> SyntaxNode {
        let k = self.base.peek_kind();
        // Plain identifier followed by `,` / `)` / `[` / `=` / `;` is the declarator name, NOT a type!
        if k == TokenKind::Identifier {
            if let Some(after_name) = self.scan_qualified_name(0) {
                let after = self.scan_dimensions(after_name);
                if self.base.peek_kind_at(after) == TokenKind::Identifier {
                    return self.parse_data_type(false);
                }
            }
            return ImplicitTypeSyntax {
                signing: Token::empty(),
                dimensions: SyntaxList::empty(),
                placeholder: Token::empty(),
            }
            .into();
        }
        self.parse_data_type(true)
    }

    fn parse_dot_member_clause(&mut self) -> Option<Box<DotMemberClauseSyntax>> {
        if self.base.peek_kind() == TokenKind::Dot {
            let dot = self.base.consume();
            let member = self.base.expect(TokenKind::Identifier);
            Some(Box::new(DotMemberClauseSyntax { dot, member }))
        } else {
            None
        }
    }

    fn parse_non_ansi_port_list(&mut self) -> SyntaxNode {
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let mut ports = SeparatedSyntaxList::empty();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseParenthesis {
            let k = self.base.peek_kind();
            if k == TokenKind::Comma {
                ports.push_node(
                    EmptyNonAnsiPortSyntax {
                        placeholder: Token::empty(),
                    }
                    .into(),
                );
                ports.push_token(self.base.consume());
                continue;
            }
            if k == TokenKind::Dot {
                let dot = self.base.consume();
                let name = self.base.expect(TokenKind::Identifier);
                let open_p = self.base.expect(TokenKind::OpenParenthesis);
                let expr = if self.base.peek_kind() == TokenKind::CloseParenthesis {
                    None
                } else {
                    Some(Box::new(self.parse_port_expression()))
                };
                let close_p = self.base.expect(TokenKind::CloseParenthesis);
                ports.push_node(
                    ExplicitNonAnsiPortSyntax {
                        dot,
                        name,
                        open_paren: open_p,
                        expr,
                        close_paren: close_p,
                    }
                    .into(),
                );
            } else {
                let expr = self.parse_port_expression();
                ports.push_node(
                    ImplicitNonAnsiPortSyntax {
                        expr: Box::new(expr),
                    }
                    .into(),
                );
            }
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                ports.push_token(comma);
            } else {
                break;
            }
        }
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        NonAnsiPortListSyntax {
            open_paren,
            ports,
            close_paren,
        }
        .into()
    }

    fn parse_port_expression(&mut self) -> SyntaxNode {
        if self.base.peek_kind() == TokenKind::OpenBrace {
            let open_brace = self.base.consume();
            let mut references = SeparatedSyntaxList::empty();
            while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseBrace {
                references.push_node(self.parse_port_reference());
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    references.push_token(comma);
                } else {
                    break;
                }
            }
            let close_brace = self.base.expect(TokenKind::CloseBrace);
            PortConcatenationSyntax {
                open_brace,
                references,
                close_brace,
            }
            .into()
        } else {
            self.parse_port_reference().into()
        }
    }

    fn parse_port_reference(&mut self) -> PortReferenceSyntax {
        let name = self.base.expect(TokenKind::Identifier);
        let select = if self.base.peek_kind() == TokenKind::OpenBracket {
            Some(Box::new(self.parse_element_select()))
        } else {
            None
        };
        PortReferenceSyntax { name, select }
    }

    fn parse_anonymous_program(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::ProgramKeyword);
        let semi = self.base.expect(TokenKind::Semicolon);
        let mut members = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndProgramKeyword {
            if let Some(m) = self.parse_member() {
                members.push(m);
            } else {
                self.base.skip_token();
            }
        }
        let endkeyword = self.base.expect(TokenKind::EndProgramKeyword);
        AnonymousProgramSyntax {
            attributes,
            keyword,
            semi,
            members: SyntaxList::new(members),
            endkeyword,
        }
        .into()
    }

    // --- Parameters, Data, Nets, Typedefs, Ports, Imports ---

    pub fn parse_parameter_declaration_statement(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let mut in_type_param = false;
        let parameter = self.parse_parameter_declaration(false, &mut in_type_param);
        let semi = self.base.expect(TokenKind::Semicolon);
        ParameterDeclarationStatementSyntax {
            attributes,
            parameter: Box::new(parameter),
            semi,
        }
        .into()
    }

    fn parse_parameter_declaration(&mut self, in_port_list: bool, in_type_param: &mut bool) -> SyntaxNode {
        let keyword = match self.base.peek_kind() {
            TokenKind::ParameterKeyword | TokenKind::LocalParamKeyword => self.base.consume(),
            _ => Token::empty(),
        };
        if !keyword.is_empty() {
            *in_type_param = false;
        }

        let explicit_type_kw = self.base.peek_kind() == TokenKind::TypeKeyword
            && self.base.peek_kind_at(1) != TokenKind::OpenParenthesis;
        let mut inherited_type = false;
        if !explicit_type_kw && in_port_list && *in_type_param {
            let k = self.base.peek_kind();
            let mut starts_value_type = SyntaxFacts::get_integer_type(k) != SyntaxKind::Unknown
                || SyntaxFacts::get_keyword_type(k) != SyntaxKind::Unknown
                || matches!(
                    k,
                    TokenKind::SignedKeyword
                        | TokenKind::UnsignedKeyword
                        | TokenKind::OpenBracket
                        | TokenKind::StructKeyword
                        | TokenKind::UnionKeyword
                        | TokenKind::EnumKeyword
                        | TokenKind::VirtualKeyword
                        | TokenKind::TypeKeyword
                );
            if !starts_value_type
                && matches!(k, TokenKind::Identifier | TokenKind::UnitSystemName)
            {
                if let Some(after) = self.scan_qualified_name(0) {
                    let after_dims = self.scan_dimensions(after);
                    if self.base.peek_kind_at(after_dims) == TokenKind::Identifier {
                        starts_value_type = true;
                    }
                }
            }
            if starts_value_type {
                *in_type_param = false;
            } else {
                inherited_type = true;
            }
        }

        if explicit_type_kw || inherited_type {
            *in_type_param = true;
            let type_keyword = if explicit_type_kw {
                self.base.consume()
            } else {
                Token::empty()
            };
            let type_restriction = if explicit_type_kw {
                self.parse_forward_type_restriction()
            } else {
                None
            };
            let mut declarators = SeparatedSyntaxList::empty();
            loop {
                let name = self.base.expect(TokenKind::Identifier);
                let assignment = if self.base.peek_kind() == TokenKind::Equals {
                    let equals = self.base.consume();
                    // Keep the indexed path just as in an interface typedef.
                    let dotted = if self.base.peek_kind() == TokenKind::Identifier {
                        let after = self.scan_dimensions(1);
                        self.base.peek_kind_at(after) == TokenKind::Dot
                    } else { false };
                    let dt = if dotted {
                        NamedTypeSyntax {
                            name: Box::new(self.parse_name_with_options(NameOptions::None)),
                        }.into()
                    } else {
                        self.parse_data_type(false)
                    };
                    Some(Box::new(EqualsTypeClauseSyntax {
                        equals,
                        type_: Box::new(dt),
                    }))
                } else {
                    None
                };
                declarators.push_node(TypeAssignmentSyntax { name, assignment });
                if !in_port_list && self.base.peek_kind() == TokenKind::Comma {
                    declarators.push_token(self.base.consume());
                } else {
                    break;
                }
            }
            return TypeParameterDeclarationSyntax {
                keyword,
                type_keyword,
                type_restriction,
                declarators,
            }
            .into();
        }

        let data_type = self.parse_port_data_type();
        let mut declarators = SeparatedSyntaxList::empty();
        if in_port_list {
            declarators.push_node(self.parse_declarator_ex(true));
        } else {
            declarators = self.parse_declarators_ex(true);
        }
        ParameterDeclarationSyntax {
            keyword,
            type_: Box::new(data_type),
            declarators,
        }
        .into()
    }

    pub fn parse_data_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let mut modifiers = Vec::new();
        while SyntaxFacts::is_declaration_modifier(self.base.peek_kind()) {
            modifiers.push(self.base.consume());
        }
        let data_type = self.parse_port_data_type();
        let declarators = self.parse_declarators();
        let semi = self.base.expect(TokenKind::Semicolon);
        DataDeclarationSyntax {
            attributes,
            modifiers,
            type_: Box::new(data_type),
            declarators,
            semi,
        }
        .into()
    }

    fn parse_net_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let net_type = self.base.consume();
        let strength = self.parse_net_strength();
        let expansion_hint = match self.base.peek_kind() {
            TokenKind::VectoredKeyword | TokenKind::ScalaredKeyword => self.base.consume(),
            _ => Token::empty(),
        };
        let data_type = self.parse_port_data_type();
        let delay = self.parse_delay3();
        let declarators = self.parse_declarators();
        let semi = self.base.expect(TokenKind::Semicolon);
        NetDeclarationSyntax {
            attributes,
            net_type,
            strength,
            expansion_hint,
            type_: Box::new(data_type),
            delay,
            declarators,
            semi,
        }
        .into()
    }

    pub fn parse_typedef_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let typedef_keyword = self.base.expect(TokenKind::TypedefKeyword);

        // Forward typedef: `typedef [enum|struct|union|class|interface class] name;`
        if let Some(res) = self.try_parse_forward_typedef(attributes.clone(), typedef_keyword.clone())
        {
            return res;
        }

        let is_iface_typedef = if self.base.peek_kind() == TokenKind::Identifier {
            let after_dims = self.scan_dimensions(1);
            self.base.peek_kind_at(after_dims) == TokenKind::Dot
        } else {
            false
        };
        let data_type = if is_iface_typedef {
            // IEEE 1800 §6.18 interface-based typedef: `typedef iface_port[idx].type_id name;`
            NamedTypeSyntax {
                name: Box::new(self.parse_name_with_options(NameOptions::None)),
            }
            .into()
        } else {
            self.parse_data_type(false)
        };
        let name = self.base.expect(TokenKind::Identifier);
        let dimensions = self.parse_variable_dimensions();
        let semi = self.base.expect(TokenKind::Semicolon);
        TypedefDeclarationSyntax {
            attributes,
            typedef_keyword,
            type_: Box::new(data_type),
            name,
            dimensions,
            semi,
        }
        .into()
    }

    fn try_parse_forward_typedef(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
        typedef_keyword: Token,
    ) -> Option<SyntaxNode> {
        let k = self.base.peek_kind();
        // `typedef foo;`
        if k == TokenKind::Identifier && self.base.peek_kind_at(1) == TokenKind::Semicolon {
            let name = self.base.consume();
            let semi = self.base.consume();
            return Some(
                ForwardTypedefDeclarationSyntax {
                    attributes,
                    typedef_keyword,
                    type_restriction: None,
                    name,
                    semi,
                }
                .into(),
            );
        }
        // `typedef class foo;`, `typedef interface class foo;`, `typedef struct foo;`
        let is_forward = match k {
            TokenKind::ClassKeyword => true,
            TokenKind::InterfaceKeyword if self.base.peek_kind_at(1) == TokenKind::ClassKeyword => {
                true
            }
            TokenKind::EnumKeyword | TokenKind::StructKeyword | TokenKind::UnionKeyword => {
                self.base.peek_kind_at(1) == TokenKind::Identifier
                    && self.base.peek_kind_at(2) == TokenKind::Semicolon
            }
            _ => false,
        };
        if !is_forward {
            return None;
        }
        let type_restriction = self.parse_forward_type_restriction();
        let name = self.base.expect(TokenKind::Identifier);
        let semi = self.base.expect(TokenKind::Semicolon);
        Some(
            ForwardTypedefDeclarationSyntax {
                attributes,
                typedef_keyword,
                type_restriction,
                name,
                semi,
            }
            .into(),
        )
    }

    fn parse_forward_type_restriction(&mut self) -> Option<Box<ForwardTypeRestrictionSyntax>> {
        match self.base.peek_kind() {
            TokenKind::InterfaceKeyword if self.base.peek_kind_at(1) == TokenKind::ClassKeyword => {
                let keyword1 = self.base.consume();
                let keyword2 = self.base.consume();
                Some(Box::new(ForwardTypeRestrictionSyntax { keyword1, keyword2 }))
            }
            TokenKind::ClassKeyword
            | TokenKind::StructKeyword
            | TokenKind::UnionKeyword
            | TokenKind::EnumKeyword => {
                let keyword1 = self.base.consume();
                Some(Box::new(ForwardTypeRestrictionSyntax {
                    keyword1,
                    keyword2: Token::empty(),
                }))
            }
            _ => None,
        }
    }

    pub(crate) fn parse_nettype_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::NetTypeKeyword);
        let data_type = self.parse_data_type(false);
        let name = self.base.expect(TokenKind::Identifier);
        let with_function = if self.base.peek_kind() == TokenKind::WithKeyword {
            let with = self.base.consume();
            let fn_name = self.parse_name();
            Some(Box::new(WithFunctionClauseSyntax {
                with,
                name: Box::new(fn_name),
            }))
        } else {
            None
        };
        let semi = self.base.expect(TokenKind::Semicolon);
        NetTypeDeclarationSyntax {
            attributes,
            keyword,
            type_: Box::new(data_type),
            name,
            with_function,
            semi,
        }
        .into()
    }

    pub(crate) fn parse_port_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let header = self.parse_port_header(false);
        let declarators = self.parse_declarators();
        let semi = self.base.expect(TokenKind::Semicolon);
        PortDeclarationSyntax {
            attributes,
            header: Box::new(header),
            declarators,
            semi,
        }
        .into()
    }

    pub fn parse_package_import_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::ImportKeyword);
        let items = self.parse_package_import_items();
        let semi = self.base.expect(TokenKind::Semicolon);
        PackageImportDeclarationSyntax {
            attributes,
            keyword,
            items,
            semi,
        }
        .into()
    }

    fn parse_package_export_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::ExportKeyword);
        if self.base.peek_kind() == TokenKind::Star
            && self.base.peek_kind_at(1) == TokenKind::DoubleColon
            && self.base.peek_kind_at(2) == TokenKind::Star
        {
            let star1 = self.base.consume();
            let double_colon = self.base.consume();
            let star2 = self.base.consume();
            let semi = self.base.expect(TokenKind::Semicolon);
            return PackageExportAllDeclarationSyntax {
                attributes,
                keyword,
                star1,
                double_colon,
                star2,
                semi,
            }
            .into();
        }
        let items = self.parse_package_import_items();
        let semi = self.base.expect(TokenKind::Semicolon);
        PackageExportDeclarationSyntax {
            attributes,
            keyword,
            items,
            semi,
        }
        .into()
    }

    fn parse_package_import_items(&mut self) -> SeparatedSyntaxList<PackageImportItemSyntax> {
        let mut items = SeparatedSyntaxList::empty();
        loop {
            let package = self.base.expect(TokenKind::Identifier);
            let double_colon = self.base.expect(TokenKind::DoubleColon);
            let item = if self.base.peek_kind() == TokenKind::Star {
                self.base.consume()
            } else {
                self.base.expect(TokenKind::Identifier)
            };
            items.push_node(PackageImportItemSyntax {
                package,
                double_colon,
                item,
            });
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                items.push_token(comma);
            } else {
                break;
            }
        }
        items
    }

    // --- Continuous Assign, Alias, Procedural Blocks ---

    fn parse_continuous_assign(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let assign = self.base.expect(TokenKind::AssignKeyword);
        let strength = self.parse_drive_strength();
        let delay = self.parse_delay3();
        let mut assignments = SeparatedSyntaxList::empty();
        loop {
            assignments.push_node(self.parse_expression_or_assignment());
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                assignments.push_token(comma);
            } else {
                break;
            }
        }
        let semi = self.base.expect(TokenKind::Semicolon);
        ContinuousAssignSyntax {
            attributes,
            assign,
            strength,
            delay,
            assignments,
            semi,
        }
        .into()
    }

    fn parse_net_alias(&mut self, attributes: SyntaxList<AttributeInstanceSyntax>) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::AliasKeyword);
        let mut nets = SeparatedSyntaxList::empty();
        loop {
            nets.push_node(self.parse_expression());
            if let Some(eq) = self.base.consume_if(TokenKind::Equals) {
                nets.push_token(eq);
            } else {
                break;
            }
        }
        let semi = self.base.expect(TokenKind::Semicolon);
        NetAliasSyntax {
            attributes,
            keyword,
            nets,
            semi,
        }
        .into()
    }

    fn parse_procedural_block(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.consume();
        let kind = SyntaxFacts::get_procedural_block_kind(keyword.kind);
        let statement = self.parse_statement();
        ProceduralBlockSyntax {
            kind,
            attributes,
            keyword,
            statement: Box::new(statement),
        }
        .into()
    }

    // --- Generate Constructs ---

    fn parse_genvar_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::GenVarKeyword);
        let mut identifiers = SeparatedSyntaxList::empty();
        loop {
            let identifier = self.base.expect(TokenKind::Identifier);
            identifiers.push_node(IdentifierNameSyntax { identifier });
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                identifiers.push_token(comma);
            } else {
                break;
            }
        }
        let semi = self.base.expect(TokenKind::Semicolon);
        GenvarDeclarationSyntax {
            attributes,
            keyword,
            identifiers,
            semi,
        }
        .into()
    }

    fn parse_generate_region(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::GenerateKeyword);
        let mut members = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndGenerateKeyword {
            if let Some(m) = self.parse_member() {
                members.push(m);
            } else {
                self.base.skip_token();
            }
        }
        let endgenerate = self.base.expect(TokenKind::EndGenerateKeyword);
        GenerateRegionSyntax {
            attributes,
            keyword,
            members: SyntaxList::new(members),
            endgenerate,
        }
        .into()
    }

    fn parse_generate_block(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
        label: Option<Box<NamedLabelSyntax>>,
    ) -> SyntaxNode {
        let begin = self.base.expect(TokenKind::BeginKeyword);
        let begin_name = self.parse_named_block_clause();
        let mut members = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndKeyword {
            if let Some(m) = self.parse_member() {
                members.push(m);
            } else {
                self.base.skip_token();
            }
        }
        let end = self.base.expect(TokenKind::EndKeyword);
        let end_name = self.parse_named_block_clause();
        GenerateBlockSyntax {
            attributes,
            label,
            begin,
            begin_name,
            members: SyntaxList::new(members),
            end,
            end_name,
        }
        .into()
    }

    fn parse_loop_generate(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::ForKeyword);
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let genvar = self.base.consume_if_or_empty(TokenKind::GenVarKeyword);
        let identifier = self.base.expect(TokenKind::Identifier);
        let equals = self.base.expect(TokenKind::Equals);
        let initial_expr = self.parse_expression();
        let semi1 = self.base.expect(TokenKind::Semicolon);
        let stop_expr = self.parse_expression();
        let semi2 = self.base.expect(TokenKind::Semicolon);
        let iteration_expr = self.parse_expression_or_assignment();
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let block = self.parse_generate_item();
        LoopGenerateSyntax {
            attributes,
            keyword,
            open_paren,
            genvar,
            identifier,
            equals,
            initial_expr: Box::new(initial_expr),
            semi1,
            stop_expr: Box::new(stop_expr),
            semi2,
            iteration_expr: Box::new(iteration_expr),
            close_paren,
            block: Box::new(block),
        }
        .into()
    }

    fn parse_if_generate(&mut self, attributes: SyntaxList<AttributeInstanceSyntax>) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::IfKeyword);
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let condition = self.parse_expression();
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let block = self.parse_generate_item();
        let else_clause = if self.base.peek_kind() == TokenKind::ElseKeyword {
            let else_keyword = self.base.consume();
            let clause = self.parse_generate_item();
            Some(Box::new(ElseClauseSyntax {
                else_keyword,
                clause: Box::new(clause),
            }))
        } else {
            None
        };
        IfGenerateSyntax {
            attributes,
            keyword,
            open_paren,
            condition: Box::new(condition),
            close_paren,
            block: Box::new(block),
            else_clause,
        }
        .into()
    }

    fn parse_case_generate(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::CaseKeyword);
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let condition = self.parse_expression();
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let mut items = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndCaseKeyword {
            let before = self.base.consumed_count();
            if self.base.peek_kind() == TokenKind::DefaultKeyword {
                let default_keyword = self.base.consume();
                let colon = self.base.consume_if_or_empty(TokenKind::Colon);
                let clause = self.parse_generate_item();
                items.push(
                    DefaultCaseItemSyntax {
                        default_keyword,
                        colon,
                        clause: Box::new(clause),
                    }
                    .into(),
                );
            } else {
                let expressions = self.parse_expression_list(TokenKind::Colon);
                let colon = self.base.expect(TokenKind::Colon);
                let clause = self.parse_generate_item();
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
        let end_case = self.base.expect(TokenKind::EndCaseKeyword);
        CaseGenerateSyntax {
            attributes,
            keyword,
            open_paren,
            condition: Box::new(condition),
            close_paren,
            items: SyntaxList::new(items),
            end_case,
        }
        .into()
    }

    fn parse_generate_item(&mut self) -> SyntaxNode {
        self.parse_member().unwrap_or_else(|| {
            EmptyMemberSyntax {
                attributes: SyntaxList::empty(),
                qualifiers: Vec::new(),
                semi: Token::new_missing(TokenKind::Semicolon, self.base.peek().location()),
            }
            .into()
        })
    }

    // --- Instantiations (Modules, Primitives, Checkers) ---

    fn parse_hierarchy_instantiation(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let type_ = self.base.expect(TokenKind::Identifier);
        let parameters = if self.base.peek_kind() == TokenKind::Hash {
            if self.base.peek_kind_at(1) == TokenKind::OpenParenthesis {
                Some(Box::new(self.parse_parameter_value_assignment()))
            } else {
                let hash = self.base.consume();
                let val = self.parse_delay_value();
                let mut params = SeparatedSyntaxList::empty();
                params.push_node(
                    OrderedParamAssignmentSyntax {
                        expr: Box::new(val),
                    }
                    .into(),
                );
                Some(Box::new(ParameterValueAssignmentSyntax {
                    hash,
                    open_paren: Token::empty(),
                    parameters: params,
                    close_paren: Token::empty(),
                }))
            }
        } else {
            None
        };
        let instances = self.parse_hierarchical_instances();
        let semi = self.base.expect(TokenKind::Semicolon);
        HierarchyInstantiationSyntax {
            attributes,
            type_,
            parameters,
            instances,
            semi,
        }
        .into()
    }

    pub fn parse_checker_instantiation(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> CheckerInstantiationSyntax {
        let type_ = self.parse_name_with_options(NameOptions::IsType);
        let parameters = if self.base.peek_kind() == TokenKind::Hash {
            Some(Box::new(self.parse_parameter_value_assignment()))
        } else {
            None
        };
        let instances = self.parse_hierarchical_instances();
        let semi = self.base.expect(TokenKind::Semicolon);
        CheckerInstantiationSyntax {
            attributes,
            type_: Box::new(type_),
            parameters,
            instances,
            semi,
        }
    }

    fn parse_primitive_instantiation(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let type_ = self.base.consume();
        let strength = self.parse_net_strength();
        let delay = self.parse_delay3();
        let instances = self.parse_hierarchical_instances();
        let semi = self.base.expect(TokenKind::Semicolon);
        PrimitiveInstantiationSyntax {
            attributes,
            type_,
            strength,
            delay,
            instances,
            semi,
        }
        .into()
    }

    fn parse_hierarchical_instances(&mut self) -> SeparatedSyntaxList<HierarchicalInstanceSyntax> {
        let mut instances = SeparatedSyntaxList::empty();
        loop {
            let decl = if self.base.peek_kind() == TokenKind::Identifier {
                let name = self.base.consume();
                let dimensions = self.parse_variable_dimensions();
                Some(Box::new(InstanceNameSyntax { name, dimensions }))
            } else {
                None
            };
            let open_paren = self.base.expect(TokenKind::OpenParenthesis);
            let connections = self.parse_port_connections();
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            instances.push_node(HierarchicalInstanceSyntax {
                decl,
                open_paren,
                connections,
                close_paren,
            });
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                instances.push_token(comma);
            } else {
                break;
            }
        }
        instances
    }

    fn parse_port_connections(&mut self) -> SeparatedSyntaxList<SyntaxNode> {
        let mut connections = SeparatedSyntaxList::empty();
        if self.base.peek_kind() == TokenKind::CloseParenthesis {
            return connections;
        }
        loop {
            if self.base.is_at_end() || self.base.peek_kind() == TokenKind::CloseParenthesis {
                break;
            }
            if self.base.peek_kind() == TokenKind::Comma {
                connections.push_node(
                    EmptyPortConnectionSyntax {
                        attributes: SyntaxList::empty(),
                        placeholder: Token::empty(),
                    }
                    .into(),
                );
                connections.push_token(self.base.consume());
                if self.base.peek_kind() == TokenKind::CloseParenthesis {
                    connections.push_node(
                        EmptyPortConnectionSyntax {
                            attributes: SyntaxList::empty(),
                            placeholder: Token::empty(),
                        }
                        .into(),
                    );
                    break;
                }
                continue;
            }
            let attributes = self.parse_attributes();
            if self.base.peek_kind() == TokenKind::Dot {
                let dot = self.base.consume();
                if self.base.peek_kind() == TokenKind::Star {
                    let star = self.base.consume();
                    connections.push_node(
                        WildcardPortConnectionSyntax {
                            attributes,
                            dot,
                            star,
                        }
                        .into(),
                    );
                } else {
                    let name = self.base.expect(TokenKind::Identifier);
                    let (open_paren, expr, close_paren) =
                        if self.base.peek_kind() == TokenKind::OpenParenthesis {
                            let op = self.base.consume();
                            let e = if self.base.peek_kind() == TokenKind::CloseParenthesis {
                                None
                            } else {
                                Some(Box::new(self.parse_property_expr()))
                            };
                            let cp = self.base.expect(TokenKind::CloseParenthesis);
                            (op, e, cp)
                        } else {
                            (Token::empty(), None, Token::empty())
                        };
                    connections.push_node(
                        NamedPortConnectionSyntax {
                            attributes,
                            dot,
                            name,
                            open_paren,
                            expr,
                            close_paren,
                        }
                        .into(),
                    );
                }
            } else {
                let expr = self.parse_property_expr();
                connections.push_node(
                    OrderedPortConnectionSyntax {
                        attributes,
                        expr: Box::new(expr),
                    }
                    .into(),
                );
            }

            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                connections.push_token(comma);
                if self.base.peek_kind() == TokenKind::CloseParenthesis {
                    connections.push_node(
                        EmptyPortConnectionSyntax {
                            attributes: SyntaxList::empty(),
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
        connections
    }

    // --- Functions & Tasks ---

    fn parse_function_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let is_task = self.base.peek_kind() == TokenKind::TaskKeyword;
        let prototype = self.parse_function_prototype();
        let semi = self.base.expect(TokenKind::Semicolon);
        let end_kind = if is_task {
            TokenKind::EndTaskKeyword
        } else {
            TokenKind::EndFunctionKeyword
        };

        let mut items = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != end_kind {
            // Non-ANSI port declarations inside function/task body
            if SyntaxFacts::is_port_direction(self.base.peek_kind())
                || (self.base.peek_kind() == TokenKind::ConstKeyword
                    && self.base.peek_kind_at(1) == TokenKind::RefKeyword)
            {
                items.push(self.parse_port_declaration(SyntaxList::empty()));
            } else {
                let item = self.parse_block_items(|k| {
                    k == end_kind || SyntaxFacts::is_port_direction(k)
                });
                items.extend(item.items);
                if !self.base.is_at_end()
                    && self.base.peek_kind() != end_kind
                    && !SyntaxFacts::is_port_direction(self.base.peek_kind())
                    && !(self.base.peek_kind() == TokenKind::ConstKeyword
                        && self.base.peek_kind_at(1) == TokenKind::RefKeyword)
                {
                    self.base.skip_token();
                }
            }
        }
        let end = self.base.expect(end_kind);
        let end_block_name = self.parse_named_block_clause();

        FunctionDeclarationSyntax {
            kind: if is_task {
                SyntaxKind::TaskDeclaration
            } else {
                SyntaxKind::FunctionDeclaration
            },
            attributes,
            prototype: Box::new(prototype),
            semi,
            items: SyntaxList::new(items),
            end,
            end_block_name,
        }
        .into()
    }

    pub fn parse_function_prototype(&mut self) -> FunctionPrototypeSyntax {
        let keyword = self.base.consume();
        let is_function = keyword.kind == TokenKind::FunctionKeyword;
        let mut specifiers = Vec::new();
        while self.base.peek_kind() == TokenKind::Colon {
            let colon = self.base.consume();
            let kw = self.base.consume();
            specifiers.push(ClassSpecifierSyntax { colon, keyword: kw });
        }
        let lifetime = if SyntaxFacts::is_lifetime_modifier(self.base.peek_kind()) {
            self.base.consume()
        } else {
            Token::empty()
        };

        let return_type = if is_function {
            if self.is_function_name_without_return_type() {
                ImplicitTypeSyntax {
                    signing: Token::empty(),
                    dimensions: SyntaxList::empty(),
                    placeholder: Token::empty(),
                }
                .into()
            } else {
                self.parse_data_type(true)
            }
        } else {
            ImplicitTypeSyntax {
                signing: Token::empty(),
                dimensions: SyntaxList::empty(),
                placeholder: Token::empty(),
            }
            .into()
        };

        let name = if self.base.peek_kind() == TokenKind::NewKeyword {
            let kw = self.base.consume();
            KeywordNameSyntax {
                kind: SyntaxKind::ConstructorName,
                keyword: kw,
            }
            .into()
        } else {
            self.parse_name_with_options(NameOptions::None)
        };

        let port_list = if self.base.peek_kind() == TokenKind::OpenParenthesis {
            Some(Box::new(self.parse_function_port_list()))
        } else {
            None
        };

        FunctionPrototypeSyntax {
            keyword,
            specifiers: SyntaxList::new(specifiers),
            lifetime,
            return_type: Box::new(return_type),
            name: Box::new(name),
            port_list,
        }
    }

    fn is_function_name_without_return_type(&mut self) -> bool {
        let k = self.base.peek_kind();
        if k == TokenKind::NewKeyword {
            return true;
        }
        if k == TokenKind::Identifier {
            // Walk qualified name allowing trailing `::new` or `.method` (interface extern method)
            let mut idx = 1usize;
            loop {
                if self.base.peek_kind_at(idx) == TokenKind::Hash
                    && self.base.peek_kind_at(idx + 1) == TokenKind::OpenParenthesis
                {
                    let Some(after) = self.scan_balanced_parens(idx + 1) else {
                        return false;
                    };
                    idx = after;
                }
                if self.base.peek_kind_at(idx) == TokenKind::DoubleColon {
                    idx += 1;
                    let nk = self.base.peek_kind_at(idx);
                    if nk == TokenKind::NewKeyword {
                        let next = self.base.peek_kind_at(idx + 1);
                        return matches!(next, TokenKind::OpenParenthesis | TokenKind::Semicolon);
                    }
                    if nk != TokenKind::Identifier {
                        return false;
                    }
                    idx += 1;
                } else if self.base.peek_kind_at(idx) == TokenKind::Dot
                    && self.base.peek_kind_at(idx + 1) == TokenKind::Identifier
                {
                    idx += 2;
                    break;
                } else {
                    break;
                }
            }
            let next = self.base.peek_kind_at(idx);
            return matches!(next, TokenKind::OpenParenthesis | TokenKind::Semicolon);
        }
        false
    }

    pub fn parse_function_port_list(&mut self) -> FunctionPortListSyntax {
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let mut ports = SeparatedSyntaxList::empty();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseParenthesis {
            if self.base.peek_kind() == TokenKind::DefaultKeyword {
                let keyword = self.base.consume();
                ports.push_node(DefaultFunctionPortSyntax { keyword }.into());
            } else {
                let attributes = self.parse_attributes();
                let const_keyword = self.base.consume_if_or_empty(TokenKind::ConstKeyword);
                let direction = if SyntaxFacts::is_port_direction(self.base.peek_kind()) {
                    self.base.consume()
                } else {
                    Token::empty()
                };
                let static_keyword = self.base.consume_if_or_empty(TokenKind::StaticKeyword);
                let var_keyword = self.base.consume_if_or_empty(TokenKind::VarKeyword);
                let dt = self.parse_port_data_type();
                let pk = self.base.peek_kind();
                let declarator = if (dt.kind() != SyntaxKind::ImplicitType
                    || !direction.is_empty()
                    || !var_keyword.is_empty()
                    || !const_keyword.is_empty())
                    && matches!(
                        pk,
                        TokenKind::Comma
                            | TokenKind::CloseParenthesis
                            | TokenKind::Equals
                            | TokenKind::OpenBracket
                    )
                {
                    // IEEE 1800 §8.20 / §13.5 / §35.5.4: unnamed formal argument in prototype/DPI/modport
                    let dimensions = self.parse_variable_dimensions();
                    let initializer = if self.base.peek_kind() == TokenKind::Equals {
                        Some(Box::new(self.parse_equals_value_clause()))
                    } else {
                        None
                    };
                    DeclaratorSyntax {
                        name: Token::empty(),
                        dimensions,
                        initializer,
                    }
                } else {
                    self.parse_declarator()
                };
                ports.push_node(
                    FunctionPortSyntax {
                        attributes,
                        const_keyword,
                        direction,
                        static_keyword,
                        var_keyword,
                        data_type: Some(Box::new(dt)),
                        declarator: Box::new(declarator),
                    }
                    .into(),
                );
            }
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                ports.push_token(comma);
            } else {
                break;
            }
        }
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        FunctionPortListSyntax {
            open_paren,
            ports,
            close_paren,
        }
    }

    // --- Classes & Constraints ---

    fn parse_class_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let virtual_or_interface = match self.base.peek_kind() {
            TokenKind::VirtualKeyword | TokenKind::InterfaceKeyword => self.base.consume(),
            _ => Token::empty(),
        };
        let class_keyword = self.base.expect(TokenKind::ClassKeyword);
        let final_specifier = if self.base.peek_kind() == TokenKind::Colon {
            let colon = self.base.consume();
            let keyword = self.base.consume();
            Some(Box::new(ClassSpecifierSyntax { colon, keyword }))
        } else if matches!(
            self.base.peek_kind(),
            TokenKind::StaticKeyword | TokenKind::AutomaticKeyword
        ) {
            // IEEE 1800-2017 §8.3 optional class lifetime
            Some(Box::new(ClassSpecifierSyntax {
                colon: Token::empty(),
                keyword: self.base.consume(),
            }))
        } else {
            None
        };
        let name = self.base.expect(TokenKind::Identifier);
        self.meta.class_names.push(name.value_text().to_string());

        let parameters = if self.base.peek_kind() == TokenKind::Hash {
            Some(Box::new(self.parse_parameter_port_list()))
        } else {
            None
        };

        let mut extends_clause = None;
        let mut implements_clause = None;
        if virtual_or_interface.kind == TokenKind::InterfaceKeyword
            && self.base.peek_kind() == TokenKind::ExtendsKeyword
        {
            // IEEE 1800 §8.26: interface class may extend multiple interface classes
            let keyword = self.base.consume();
            let mut bases = SeparatedSyntaxList::empty();
            loop {
                bases.push_node(self.parse_name_with_options(NameOptions::IsType));
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    bases.push_token(comma);
                } else {
                    break;
                }
            }
            implements_clause = Some(Box::new(ImplementsClauseSyntax {
                keyword,
                interfaces: bases,
            }));
        } else if self.base.peek_kind() == TokenKind::ExtendsKeyword {
            let keyword = self.base.consume();
            let base_name = self.parse_name_with_options(NameOptions::IsType);
            let (arguments, defaulted_arg) = if self.base.peek_kind() == TokenKind::OpenParenthesis
            {
                if self.base.peek_kind_at(1) == TokenKind::DefaultKeyword
                    && self.base.peek_kind_at(2) == TokenKind::CloseParenthesis
                {
                    let op = self.base.consume();
                    let dk = self.base.consume();
                    let cp = self.base.consume();
                    (
                        None,
                        Some(Box::new(DefaultExtendsClauseArgSyntax {
                            open_paren: op,
                            default_keyword: dk,
                            close_paren: cp,
                        })),
                    )
                } else {
                    (Some(Box::new(self.parse_argument_list())), None)
                }
            } else {
                (None, None)
            };
            extends_clause = Some(Box::new(ExtendsClauseSyntax {
                keyword,
                base_name: Box::new(base_name),
                arguments,
                defaulted_arg,
            }));
        }

        if implements_clause.is_none() && self.base.peek_kind() == TokenKind::ImplementsKeyword {
            let keyword = self.base.consume();
            let mut interfaces = SeparatedSyntaxList::empty();
            loop {
                interfaces.push_node(self.parse_name_with_options(NameOptions::IsType));
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    interfaces.push_token(comma);
                } else {
                    break;
                }
            }
            implements_clause = Some(Box::new(ImplementsClauseSyntax {
                keyword,
                interfaces,
            }));
        }

        let semi = self.base.expect(TokenKind::Semicolon);
        let mut items = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndClassKeyword {
            let before = self.base.peek().location();
            if let Some(item) = self.parse_class_item() {
                items.push(item);
            } else {
                let loc = self.base.peek().location();
                self.base.add_diag(DiagCode::ExpectedMember, loc);
                self.base.skip_token();
            }
            if self.base.peek().location() == before {
                self.base.skip_token();
            }
        }
        let end_class = self.base.expect(TokenKind::EndClassKeyword);
        let end_block_name = self.parse_named_block_clause();

        ClassDeclarationSyntax {
            attributes,
            virtual_or_interface,
            class_keyword,
            final_specifier,
            name,
            parameters,
            extends_clause,
            implements_clause,
            semi,
            items: SyntaxList::new(items),
            end_class,
            end_block_name,
        }
        .into()
    }

    fn parse_class_item(&mut self) -> Option<SyntaxNode> {
        let attributes = self.parse_attributes();
        if self.base.peek_kind() == TokenKind::EndClassKeyword || self.base.is_at_end() {
            return None;
        }
        if self.base.peek_kind() == TokenKind::Semicolon {
            let semi = self.base.consume();
            return Some(
                EmptyMemberSyntax {
                    attributes,
                    qualifiers: Vec::new(),
                    semi,
                }
                .into(),
            );
        }

        // Handle `virtual class` / `interface class` nested class declarations (IEEE 1800-2023 §8.26)
        if matches!(
            self.base.peek_kind(),
            TokenKind::InterfaceKeyword | TokenKind::VirtualKeyword
        ) && self.base.peek_kind_at(1) == TokenKind::ClassKeyword
        {
            return Some(self.parse_class_declaration(attributes));
        }

        let mut qualifiers = Vec::new();
        while SyntaxFacts::is_member_qualifier(self.base.peek_kind()) {
            // Don't eat `virtual` if followed by `interface` (virtual interface property type)
            if self.base.peek_kind() == TokenKind::VirtualKeyword
                && !matches!(
                    self.base.peek_kind_at(1),
                    TokenKind::FunctionKeyword
                        | TokenKind::TaskKeyword
                        | TokenKind::ClassKeyword
                        | TokenKind::PureKeyword
                        | TokenKind::ExternKeyword
                        | TokenKind::LocalKeyword
                        | TokenKind::ProtectedKeyword
                        | TokenKind::StaticKeyword
                )
            {
                break;
            }
            qualifiers.push(self.base.consume());
        }

        let is_extern_or_pure = qualifiers
            .iter()
            .any(|q| matches!(q.kind, TokenKind::ExternKeyword | TokenKind::PureKeyword));

        match self.base.peek_kind() {
            TokenKind::FunctionKeyword | TokenKind::TaskKeyword => {
                if is_extern_or_pure {
                    let prototype = self.parse_function_prototype();
                    let semi = self.base.expect(TokenKind::Semicolon);
                    Some(
                        ClassMethodPrototypeSyntax {
                            attributes,
                            qualifiers,
                            prototype: Box::new(prototype),
                            semi,
                        }
                        .into(),
                    )
                } else {
                    let decl = self.parse_function_declaration(SyntaxList::empty());
                    if let SyntaxNode::FunctionDeclaration(fd) = decl {
                        Some(
                            ClassMethodDeclarationSyntax {
                                attributes,
                                qualifiers,
                                declaration: fd,
                            }
                            .into(),
                        )
                    } else {
                        Some(decl)
                    }
                }
            }
            TokenKind::ConstraintKeyword => {
                Some(self.parse_constraint_declaration(attributes, qualifiers))
            }
            TokenKind::TypedefKeyword => Some(self.parse_typedef_declaration(attributes)),
            TokenKind::ParameterKeyword | TokenKind::LocalParamKeyword => {
                Some(self.parse_parameter_declaration_statement(attributes))
            }
            TokenKind::CoverGroupKeyword => Some(self.parse_covergroup_declaration(attributes)),
            TokenKind::InterfaceKeyword => {
                if self.base.peek_kind_at(1) == TokenKind::ClassKeyword {
                    Some(self.parse_class_declaration(attributes))
                } else {
                    let decl = self.parse_data_declaration(SyntaxList::empty());
                    Some(
                        ClassPropertyDeclarationSyntax {
                            attributes,
                            qualifiers,
                            declaration: Box::new(decl),
                        }
                        .into(),
                    )
                }
            }
            TokenKind::ClassKeyword => Some(self.parse_class_declaration(attributes)),
            _ => {
                let decl = self.parse_data_declaration(SyntaxList::empty());
                Some(
                    ClassPropertyDeclarationSyntax {
                        attributes,
                        qualifiers,
                        declaration: Box::new(decl),
                    }
                    .into(),
                )
            }
        }
    }

    pub fn parse_constraint_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
        qualifiers: Vec<Token>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::ConstraintKeyword);
        let mut specifiers = Vec::new();
        while self.base.peek_kind() == TokenKind::Colon {
            let colon = self.base.consume();
            let kw = self.base.consume();
            specifiers.push(ClassSpecifierSyntax { colon, keyword: kw });
        }
        let name = self.parse_name();
        if self.base.peek_kind() == TokenKind::Semicolon {
            let semi = self.base.consume();
            return ConstraintPrototypeSyntax {
                attributes,
                qualifiers,
                keyword,
                specifiers: SyntaxList::new(specifiers),
                name: Box::new(name),
                semi,
            }
            .into();
        }
        let block = self.parse_constraint_block();
        ConstraintDeclarationSyntax {
            attributes,
            qualifiers,
            keyword,
            specifiers: SyntaxList::new(specifiers),
            name: Box::new(name),
            block: Box::new(block),
        }
        .into()
    }

    pub fn parse_constraint_block(&mut self) -> ConstraintBlockSyntax {
        let open_brace = self.base.expect(TokenKind::OpenBrace);
        let mut items = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseBrace {
            let before = self.base.consumed_count();
            items.push(self.parse_constraint_item());
            // Recovery may synthesize both expression and semicolon.
            if self.base.consumed_count() == before {
                self.base.skip_token();
            }
        }
        let close_brace = self.base.expect(TokenKind::CloseBrace);
        ConstraintBlockSyntax {
            open_brace,
            items: SyntaxList::new(items),
            close_brace,
        }
    }

    fn parse_constraint_item(&mut self) -> SyntaxNode {
        // A concatenation closes before its statement terminator.
        if self.base.peek_kind() == TokenKind::OpenBrace {
            let mut depth = 1usize;
            for i in 1.. {
                match self.base.peek_kind_at(i) {
                    TokenKind::EndOfFile | TokenKind::Semicolon => return self.parse_constraint_block().into(),
                    TokenKind::CloseBrace if i == 1 => return self.parse_constraint_block().into(),
                    TokenKind::OpenBrace => depth += 1,
                    TokenKind::CloseBrace => {
                        depth -= 1;
                        if depth == 0 { break; }
                    }
                    _ => {}
                }
            }
        }
        match self.base.peek_kind() {
            TokenKind::SolveKeyword => {
                let solve = self.base.consume();
                let before_expr = self.parse_expression_list(TokenKind::BeforeKeyword);
                let before = self.base.expect(TokenKind::BeforeKeyword);
                let after_expr = self.parse_expression_list(TokenKind::Semicolon);
                let semi = self.base.expect(TokenKind::Semicolon);
                SolveBeforeConstraintSyntax {
                    solve,
                    before_expr,
                    before,
                    after_expr,
                    semi,
                }
                .into()
            }
            TokenKind::UniqueKeyword => {
                let unique = self.base.consume();
                let ranges = self.parse_range_list();
                let semi = self.base.expect(TokenKind::Semicolon);
                UniquenessConstraintSyntax {
                    unique,
                    ranges: Box::new(ranges),
                    semi,
                }
                .into()
            }
            TokenKind::DisableKeyword => {
                let disable = self.base.consume();
                let soft = self.base.expect(TokenKind::SoftKeyword);
                let name = self.parse_expression();
                let semi = self.base.expect(TokenKind::Semicolon);
                DisableConstraintSyntax {
                    disable,
                    soft,
                    name: Box::new(name),
                    semi,
                }
                .into()
            }
            TokenKind::IfKeyword => {
                let if_keyword = self.base.consume();
                let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                let condition = self.parse_expression();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                let constraints = self.parse_constraint_item();
                let else_clause = if self.base.peek_kind() == TokenKind::ElseKeyword {
                    let else_keyword = self.base.consume();
                    let else_c = self.parse_constraint_item();
                    Some(Box::new(ElseConstraintClauseSyntax {
                        else_keyword,
                        constraints: Box::new(else_c),
                    }))
                } else {
                    None
                };
                ConditionalConstraintSyntax {
                    if_keyword,
                    open_paren,
                    condition: Box::new(condition),
                    close_paren,
                    constraints: Box::new(constraints),
                    else_clause,
                }
                .into()
            }
            TokenKind::ForeachKeyword => {
                let foreach_keyword = self.base.consume();
                let loop_list = self.parse_foreach_loop_list();
                let constraints = self.parse_constraint_item();
                LoopConstraintSyntax {
                    foreach_keyword,
                    loop_list: Box::new(loop_list),
                    constraints: Box::new(constraints),
                }
                .into()
            }
            _ => {
                let soft = self.base.consume_if_or_empty(TokenKind::SoftKeyword);
                let mut c_opts = ExprOptions::default();
                c_opts.in_constraint = soft.is_empty();
                let expr = self.parse_sub_expression(c_opts, 0);
                // Implication constraint: `cond -> { ... }` (when `expr` wasn't already parsed with `->`, or if `->` precedes `{`)
                if soft.is_empty() && self.base.peek_kind() == TokenKind::MinusArrow {
                    let arrow = self.base.consume();
                    let constraints = self.parse_constraint_item();
                    return ImplicationConstraintSyntax {
                        left: Box::new(expr),
                        arrow,
                        constraints: Box::new(constraints),
                    }
                    .into();
                }
                let semi = self.base.expect(TokenKind::Semicolon);
                ExpressionConstraintSyntax {
                    soft,
                    expr: Box::new(expr),
                    semi,
                }
                .into()
            }
        }
    }

    // --- Modport, Clocking, Covergroup ---

    fn parse_modport_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::ModPortKeyword);
        let mut items = SeparatedSyntaxList::empty();
        loop {
            let name = self.base.expect(TokenKind::Identifier);
            let open_paren = self.base.expect(TokenKind::OpenParenthesis);
            let mut ports = SeparatedSyntaxList::empty();
            while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseParenthesis {
                let port_attrs = self.parse_attributes();
                match self.base.peek_kind() {
                    TokenKind::ClockingKeyword => {
                        let clocking = self.base.consume();
                        let cname = self.base.expect(TokenKind::Identifier);
                        ports.push_node(
                            ModportClockingPortSyntax {
                                attributes: port_attrs,
                                clocking,
                                name: cname,
                            }
                            .into(),
                        );
                    }
                    TokenKind::ImportKeyword | TokenKind::ExportKeyword => {
                        let import_export = self.base.consume();
                        let mut sub_ports = SeparatedSyntaxList::empty();
                        loop {
                            if matches!(
                                self.base.peek_kind(),
                                TokenKind::FunctionKeyword | TokenKind::TaskKeyword
                            ) {
                                let proto = self.parse_function_prototype();
                                sub_ports.push_node(
                                    ModportSubroutinePortSyntax {
                                        prototype: Box::new(proto),
                                    }
                                    .into(),
                                );
                            } else {
                                let id = self.base.expect(TokenKind::Identifier);
                                sub_ports.push_node(ModportNamedPortSyntax { name: id }.into());
                            }
                            if self.base.peek_kind() == TokenKind::Comma
                                && !SyntaxFacts::is_possible_modport_port(self.base.peek_kind_at(1))
                            {
                                sub_ports.push_token(self.base.consume());
                            } else {
                                break;
                            }
                        }
                        ports.push_node(
                            ModportSubroutinePortListSyntax {
                                attributes: port_attrs,
                                import_export,
                                ports: sub_ports,
                            }
                            .into(),
                        );
                    }
                    _ => {
                        let direction = self.base.consume();
                        let mut simple_ports = SeparatedSyntaxList::empty();
                        loop {
                            if self.base.peek_kind() == TokenKind::Dot {
                                let dot = self.base.consume();
                                let pname = self.base.expect(TokenKind::Identifier);
                                let op = self.base.expect(TokenKind::OpenParenthesis);
                                let expr = if self.base.peek_kind() == TokenKind::CloseParenthesis {
                                    None
                                } else {
                                    Some(Box::new(self.parse_expression()))
                                };
                                let cp = self.base.expect(TokenKind::CloseParenthesis);
                                simple_ports.push_node(
                                    ModportExplicitPortSyntax {
                                        dot,
                                        name: pname,
                                        open_paren: op,
                                        expr,
                                        close_paren: cp,
                                    }
                                    .into(),
                                );
                            } else {
                                let pname = self.base.expect(TokenKind::Identifier);
                                simple_ports.push_node(ModportNamedPortSyntax { name: pname }.into());
                            }
                            if self.base.peek_kind() == TokenKind::Comma
                                && !SyntaxFacts::is_possible_modport_port(self.base.peek_kind_at(1))
                            {
                                simple_ports.push_token(self.base.consume());
                            } else {
                                break;
                            }
                        }
                        ports.push_node(
                            ModportSimplePortListSyntax {
                                attributes: port_attrs,
                                direction,
                                ports: simple_ports,
                            }
                            .into(),
                        );
                    }
                }
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    ports.push_token(comma);
                } else {
                    break;
                }
            }
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            items.push_node(ModportItemSyntax {
                name,
                ports: Box::new(AnsiPortListSyntax {
                    open_paren,
                    ports,
                    close_paren,
                }),
            });
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                items.push_token(comma);
            } else {
                break;
            }
        }
        let semi = self.base.expect(TokenKind::Semicolon);
        ModportDeclarationSyntax {
            attributes,
            keyword,
            items,
            semi,
        }
        .into()
    }

    fn parse_clocking_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let global_or_default = match self.base.peek_kind() {
            TokenKind::GlobalKeyword | TokenKind::DefaultKeyword => self.base.consume(),
            _ => Token::empty(),
        };
        let clocking = self.base.expect(TokenKind::ClockingKeyword);
        let block_name = self.base.consume_if_or_empty(TokenKind::Identifier);
        let at = self.base.expect(TokenKind::At);
        let event = if self.base.peek_kind() == TokenKind::OpenParenthesis {
            let op = self.base.consume();
            let inner = self.parse_event_expression();
            let cp = self.base.expect(TokenKind::CloseParenthesis);
            ParenthesizedEventExpressionSyntax {
                open_paren: op,
                expr: Box::new(inner),
                close_paren: cp,
            }
            .into()
        } else {
            self.parse_event_expression()
        };
        let semi = self.base.expect(TokenKind::Semicolon);
        let mut items = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndClockingKeyword {
            match self.base.peek_kind() {
                TokenKind::DefaultKeyword => {
                    let keyword = self.base.consume();
                    let direction = self.parse_clocking_direction();
                    let s = self.base.expect(TokenKind::Semicolon);
                    items.push(
                        DefaultSkewItemSyntax {
                            attributes: SyntaxList::empty(),
                            keyword,
                            direction: Box::new(direction),
                            semi: s,
                        }
                        .into(),
                    );
                }
                TokenKind::InputKeyword | TokenKind::OutputKeyword | TokenKind::InOutKeyword => {
                    let direction = self.parse_clocking_direction();
                    let mut decls = SeparatedSyntaxList::empty();
                    loop {
                        let name = self.base.expect(TokenKind::Identifier);
                        let value = if self.base.peek_kind() == TokenKind::Equals {
                            Some(Box::new(self.parse_equals_value_clause()))
                        } else {
                            None
                        };
                        decls.push_node(AttributeSpecSyntax { name, value });
                        if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                            decls.push_token(comma);
                        } else {
                            break;
                        }
                    }
                    let s = self.base.expect(TokenKind::Semicolon);
                    items.push(
                        ClockingItemSyntax {
                            attributes: SyntaxList::empty(),
                            direction: Box::new(direction),
                            decls,
                            semi: s,
                        }
                        .into(),
                    );
                }
                _ => {
                    if let Some(m) = self.parse_member() {
                        items.push(m);
                    } else {
                        self.base.skip_token();
                    }
                }
            }
        }
        let end_clocking = self.base.expect(TokenKind::EndClockingKeyword);
        let end_block_name = self.parse_named_block_clause();
        ClockingDeclarationSyntax {
            attributes,
            global_or_default,
            clocking,
            block_name,
            at,
            event: Box::new(event),
            semi,
            items: SyntaxList::new(items),
            end_clocking,
            end_block_name,
        }
        .into()
    }

    fn parse_clocking_direction(&mut self) -> ClockingDirectionSyntax {
        let mut input = Token::empty();
        let mut input_skew = None;
        let mut output = Token::empty();
        let mut output_skew = None;
        if self.base.peek_kind() == TokenKind::InOutKeyword {
            input = self.base.consume();
            return ClockingDirectionSyntax {
                input,
                input_skew,
                output,
                output_skew,
            };
        }
        if self.base.peek_kind() == TokenKind::InputKeyword {
            input = self.base.consume();
            input_skew = self.parse_clocking_skew();
        }
        if self.base.peek_kind() == TokenKind::OutputKeyword {
            output = self.base.consume();
            output_skew = self.parse_clocking_skew();
        }
        ClockingDirectionSyntax {
            input,
            input_skew,
            output,
            output_skew,
        }
    }

    fn parse_clocking_skew(&mut self) -> Option<Box<ClockingSkewSyntax>> {
        let edge = match self.base.peek_kind() {
            TokenKind::PosEdgeKeyword | TokenKind::NegEdgeKeyword | TokenKind::EdgeKeyword => {
                self.base.consume()
            }
            _ => Token::empty(),
        };
        let delay = if self.base.peek_kind() == TokenKind::Hash {
            Some(Box::new(self.parse_timing_control()))
        } else {
            None
        };
        if edge.is_empty() && delay.is_none() {
            None
        } else {
            Some(Box::new(ClockingSkewSyntax { edge, delay }))
        }
    }

    fn parse_covergroup_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let covergroup = self.base.expect(TokenKind::CoverGroupKeyword);
        let extends = self.base.consume_if_or_empty(TokenKind::ExtendsKeyword);
        let name = self.base.expect(TokenKind::Identifier);
        let port_list = if self.base.peek_kind() == TokenKind::OpenParenthesis {
            Some(Box::new(self.parse_function_port_list()))
        } else {
            None
        };
        let event = if self.base.peek_kind() == TokenKind::At {
            Some(Box::new(self.parse_event_control()))
        } else if self.base.peek_kind() == TokenKind::WithKeyword {
            let with = self.base.consume();
            let function = self.base.expect(TokenKind::FunctionKeyword);
            let sample = self.base.expect(TokenKind::Identifier);
            let pl = if self.base.peek_kind() == TokenKind::OpenParenthesis {
                Some(Box::new(self.parse_function_port_list()))
            } else {
                None
            };
            Some(Box::new(
                WithFunctionSampleSyntax {
                    with,
                    function,
                    sample,
                    port_list: pl,
                }
                .into(),
            ))
        } else if self.base.peek_kind() == TokenKind::DoubleAt {
            // IEEE 1800 §19.3: `@@(begin foo or end bar)` block event expression
            let atat = self.base.consume();
            let open_paren = self.base.expect(TokenKind::OpenParenthesis);
            let parse_primary_block_ev = |p: &mut Self| -> SyntaxNode {
                let keyword = if matches!(
                    p.base.peek_kind(),
                    TokenKind::BeginKeyword | TokenKind::EndKeyword
                ) {
                    p.base.consume()
                } else {
                    p.base.expect(TokenKind::BeginKeyword)
                };
                let name = p.parse_name();
                PrimaryBlockEventExpressionSyntax {
                    keyword,
                    name: Box::new(name),
                }
                .into()
            };
            let mut be = parse_primary_block_ev(self);
            while self.base.peek_kind() == TokenKind::OrKeyword {
                let or_keyword = self.base.consume();
                let right = parse_primary_block_ev(self);
                be = BinaryBlockEventExpressionSyntax {
                    left: Box::new(be),
                    or_keyword,
                    right: Box::new(right),
                }
                .into();
            }
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            Some(Box::new(
                BlockCoverageEventSyntax {
                    atat,
                    open_paren,
                    expr: Box::new(be),
                    close_paren,
                }
                .into(),
            ))
        } else {
            None
        };
        let semi = self.base.expect(TokenKind::Semicolon);
        let mut members = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndGroupKeyword {
            let before = self.base.peek().location();
            let m_attrs = self.parse_attributes();
            if self.base.peek_kind() == TokenKind::Semicolon {
                members.push(
                    EmptyMemberSyntax {
                        attributes: m_attrs,
                        qualifiers: Vec::new(),
                        semi: self.base.consume(),
                    }
                    .into(),
                );
                continue;
            }
            if matches!(
                self.base.peek_kind(),
                TokenKind::FunctionKeyword | TokenKind::TaskKeyword
            ) {
                members.push(self.parse_function_declaration(m_attrs));
                continue;
            }
            if self.base.peek_kind() == TokenKind::TypedefKeyword {
                members.push(self.parse_typedef_declaration(m_attrs));
                continue;
            }
            // Check for typed coverpoint: `<data_type> <label>: coverpoint <expr>`
            let mut has_cp_type = false;
            if !matches!(
                self.base.peek_kind(),
                TokenKind::CoverPointKeyword | TokenKind::CrossKeyword
            ) && !(self.base.peek_kind() == TokenKind::Identifier
                && self.base.peek_kind_at(1) == TokenKind::Colon)
            {
                if SyntaxFacts::is_possible_data_type(self.base.peek_kind())
                    && self.base.peek_kind() != TokenKind::Identifier
                {
                    has_cp_type = true;
                } else if self.base.peek_kind() == TokenKind::Identifier
                    && self.base.peek_kind_at(1) == TokenKind::Identifier
                    && self.base.peek_kind_at(2) == TokenKind::Colon
                {
                    has_cp_type = true;
                }
            }
            if has_cp_type {
                let dt = self.parse_data_type(false);
                let label = self.parse_named_label();
                if self.base.peek_kind() == TokenKind::CoverPointKeyword {
                    members.push(self.parse_coverpoint(m_attrs, Some(dt), label));
                } else {
                    let expr = self.parse_expression_or_assignment();
                    let s = self.base.expect(TokenKind::Semicolon);
                    members.push(
                        CoverageOptionSyntax {
                            attributes: m_attrs,
                            expr: Box::new(expr),
                            semi: s,
                        }
                        .into(),
                    );
                }
                if self.base.peek().location() == before {
                    self.base.skip_token();
                }
                continue;
            }
            let label = self.parse_named_label();
            match self.base.peek_kind() {
                TokenKind::CoverPointKeyword => {
                    members.push(self.parse_coverpoint(m_attrs, None, label));
                }
                TokenKind::CrossKeyword => {
                    members.push(self.parse_cover_cross(m_attrs, label));
                }
                _ => {
                    let expr = self.parse_expression_or_assignment();
                    let s = self.base.expect(TokenKind::Semicolon);
                    members.push(
                        CoverageOptionSyntax {
                            attributes: m_attrs,
                            expr: Box::new(expr),
                            semi: s,
                        }
                        .into(),
                    );
                }
            }
            if self.base.peek().location() == before {
                self.base.skip_token();
            }
        }
        let endgroup = self.base.expect(TokenKind::EndGroupKeyword);
        let end_block_name = self.parse_named_block_clause();
        CovergroupDeclarationSyntax {
            attributes,
            covergroup,
            extends,
            name,
            port_list,
            event,
            semi,
            members: SyntaxList::new(members),
            endgroup,
            end_block_name,
        }
        .into()
    }

    fn parse_coverpoint(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
        dt: Option<SyntaxNode>,
        label: Option<Box<NamedLabelSyntax>>,
    ) -> SyntaxNode {
        let coverpoint = self.base.expect(TokenKind::CoverPointKeyword);
        let expr = self.parse_expression();
        let iff = self.parse_coverage_iff_clause();
        let (open_brace, members, close_brace, empty_semi) =
            if self.base.peek_kind() == TokenKind::OpenBrace {
                let ob = self.base.consume();
                let mut ms = Vec::new();
                while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseBrace {
                    let before = self.base.peek().location();
                    ms.push(self.parse_coverage_bins_or_option(false));
                    if self.base.peek().location() == before {
                        self.base.skip_token();
                    }
                }
                let cb = self.base.expect(TokenKind::CloseBrace);
                (ob, SyntaxList::new(ms), cb, Token::empty())
            } else {
                (
                    Token::empty(),
                    SyntaxList::empty(),
                    Token::empty(),
                    self.base.expect(TokenKind::Semicolon),
                )
            };
        let type_node = dt.unwrap_or_else(|| {
            ImplicitTypeSyntax {
                signing: Token::empty(),
                dimensions: SyntaxList::empty(),
                placeholder: Token::empty(),
            }
            .into()
        });
        CoverpointSyntax {
            attributes,
            type_: Box::new(type_node),
            label,
            coverpoint,
            expr: Box::new(expr),
            iff,
            open_brace,
            members,
            close_brace,
            empty_semi,
        }
        .into()
    }

    fn parse_cover_cross(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
        label: Option<Box<NamedLabelSyntax>>,
    ) -> SyntaxNode {
        let cross = self.base.expect(TokenKind::CrossKeyword);
        let mut items = SeparatedSyntaxList::empty();
        loop {
            items.push_node(self.parse_name());
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                items.push_token(comma);
            } else {
                break;
            }
        }
        let iff = self.parse_coverage_iff_clause();
        let (open_brace, members, close_brace, empty_semi) =
            if self.base.peek_kind() == TokenKind::OpenBrace {
                let ob = self.base.consume();
                let mut ms = Vec::new();
                while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseBrace {
                    let before = self.base.peek().location();
                    ms.push(self.parse_coverage_bins_or_option(true));
                    if self.base.peek().location() == before {
                        self.base.skip_token();
                    }
                }
                let cb = self.base.expect(TokenKind::CloseBrace);
                (ob, SyntaxList::new(ms), cb, Token::empty())
            } else {
                (
                    Token::empty(),
                    SyntaxList::empty(),
                    Token::empty(),
                    self.base.expect(TokenKind::Semicolon),
                )
            };
        CoverCrossSyntax {
            attributes,
            label,
            cross,
            items,
            iff,
            open_brace,
            members,
            close_brace,
            empty_semi,
        }
        .into()
    }

    fn parse_coverage_iff_clause(&mut self) -> Option<Box<CoverageIffClauseSyntax>> {
        if self.base.peek_kind() == TokenKind::IffKeyword {
            let iff = self.base.consume();
            let open_paren = self.base.expect(TokenKind::OpenParenthesis);
            let expr = self.parse_expression();
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            Some(Box::new(CoverageIffClauseSyntax {
                iff,
                open_paren,
                expr: Box::new(expr),
                close_paren,
            }))
        } else {
            None
        }
    }

    fn parse_trans_list(&mut self) -> SyntaxNode {
        let is_trans_repeat_start = |p: &mut Self| {
            p.base.peek_kind() == TokenKind::OpenBracket
                && matches!(
                    p.base.peek_kind_at(1),
                    TokenKind::Star | TokenKind::MinusArrow | TokenKind::Equals
                )
        };
        let mut sets = SeparatedSyntaxList::empty();
        while self.base.peek_kind() == TokenKind::OpenParenthesis {
            let open_paren = self.base.consume();
            let mut ranges = SeparatedSyntaxList::empty();
            while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseParenthesis {
                let mut items = SeparatedSyntaxList::empty();
                while !self.base.is_at_end()
                    && !matches!(
                        self.base.peek_kind(),
                        TokenKind::CloseParenthesis | TokenKind::EqualsArrow
                    )
                    && !is_trans_repeat_start(self)
                {
                    items.push_node(self.parse_value_range_element());
                    if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                        items.push_token(comma);
                    } else {
                        break;
                    }
                }
                let repeat = if is_trans_repeat_start(self) {
                    let open_bracket = self.base.consume();
                    let specifier = self.base.consume();
                    let selector = if self.base.peek_kind() == TokenKind::CloseBracket {
                        None
                    } else {
                        Some(Box::new(self.parse_selector()))
                    };
                    let close_bracket = self.base.expect(TokenKind::CloseBracket);
                    Some(Box::new(TransRepeatRangeSyntax {
                        open_bracket,
                        specifier,
                        selector,
                        close_bracket,
                    }))
                } else {
                    None
                };
                ranges.push_node(TransRangeSyntax { items, repeat });
                if let Some(arr) = self.base.consume_if(TokenKind::EqualsArrow) {
                    ranges.push_token(arr);
                } else {
                    break;
                }
            }
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            sets.push_node(TransSetSyntax {
                open_paren,
                ranges,
                close_paren,
            });
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                sets.push_token(comma);
            } else {
                break;
            }
        }
        TransListCoverageBinInitializerSyntax { sets }.into()
    }

    fn parse_bins_select_expr(&mut self) -> SyntaxNode {
        let mut left = self.parse_bins_select_primary();
        while matches!(self.base.peek_kind(), TokenKind::DoubleAnd | TokenKind::DoubleOr) {
            let op = self.base.consume();
            let right = self.parse_bins_select_primary();
            left = BinaryBinsSelectExprSyntax {
                left: Box::new(left),
                op,
                right: Box::new(right),
            }
            .into();
        }
        left
    }

    fn parse_bins_select_condition(&mut self) -> BinsSelectConditionExprSyntax {
        let binsof = self.base.consume();
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let name = self.parse_name();
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let intersects = if self.base.peek_kind() == TokenKind::IntersectKeyword {
            let intersect = self.base.consume();
            let ranges = self.parse_range_list();
            Some(Box::new(IntersectClauseSyntax {
                intersect,
                ranges: Box::new(ranges),
            }))
        } else {
            None
        };
        BinsSelectConditionExprSyntax {
            binsof,
            open_paren,
            name: Box::new(name),
            close_paren,
            intersects,
        }
    }

    fn parse_bins_select_primary(&mut self) -> SyntaxNode {
        let mut expr: SyntaxNode = if self.base.peek_kind() == TokenKind::Exclamation
            && self.base.peek_kind_at(1) == TokenKind::BinsOfKeyword
        {
            let op = self.base.consume();
            let cond = self.parse_bins_select_condition();
            UnaryBinsSelectExprSyntax {
                op,
                expr: Box::new(cond),
            }
            .into()
        } else if self.base.peek_kind() == TokenKind::Exclamation
            && self.base.peek_kind_at(1) == TokenKind::OpenParenthesis
        {
            let bang = self.base.consume();
            let open_paren = self.base.consume();
            let inner = self.parse_bins_select_expr();
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            let paren: SyntaxNode = ParenthesizedBinsSelectExprSyntax {
                open_paren,
                expr: Box::new(inner),
                close_paren,
            }
            .into();
            PrefixUnaryExpressionSyntax {
                kind: SyntaxKind::UnaryLogicalNotExpression,
                operator_token: bang,
                attributes: SyntaxList::empty(),
                operand: Box::new(paren),
            }
            .into()
        } else if self.base.peek_kind() == TokenKind::BinsOfKeyword {
            self.parse_bins_select_condition().into()
        } else if self.base.peek_kind() == TokenKind::OpenParenthesis {
            let open_paren = self.base.consume();
            let inner = self.parse_bins_select_expr();
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            ParenthesizedBinsSelectExprSyntax {
                open_paren,
                expr: Box::new(inner),
                close_paren,
            }
            .into()
        } else {
            let e = self.parse_sub_expression(ExprOptions::default(), 4);
            let matches_clause = self.parse_matches_clause();
            SimpleBinsSelectExprSyntax {
                expr: Box::new(e),
                matches_clause,
            }
            .into()
        };
        if self.base.peek_kind() == TokenKind::WithKeyword {
            let with = self.base.consume();
            let open_paren = self.base.expect(TokenKind::OpenParenthesis);
            let filter = self.parse_expression();
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            let matches_clause = self.parse_matches_clause();
            expr = BinSelectWithFilterExprSyntax {
                expr: Box::new(expr),
                with,
                open_paren,
                filter: Box::new(filter),
                close_paren,
                matches_clause,
            }
            .into();
        }
        expr
    }

    fn parse_coverage_bins_or_option(&mut self, in_cross: bool) -> SyntaxNode {
        let attributes = self.parse_attributes();
        if self.base.peek_kind() == TokenKind::Semicolon {
            return EmptyMemberSyntax {
                attributes,
                qualifiers: Vec::new(),
                semi: self.base.consume(),
            }
            .into();
        }
        if matches!(
            self.base.peek_kind(),
            TokenKind::FunctionKeyword | TokenKind::TaskKeyword
        ) {
            return self.parse_function_declaration(attributes);
        }
        if self.base.peek_kind() == TokenKind::TypedefKeyword {
            return self.parse_typedef_declaration(attributes);
        }

        let wildcard = self.base.consume_if_or_empty(TokenKind::WildcardKeyword);
        if matches!(
            self.base.peek_kind(),
            TokenKind::BinsKeyword | TokenKind::IllegalBinsKeyword | TokenKind::IgnoreBinsKeyword
        ) {
            let keyword = self.base.consume();
            let name = self.base.expect(TokenKind::Identifier);
            let size = if self.base.peek_kind() == TokenKind::OpenBracket {
                let ob = self.base.consume();
                let e = if self.base.peek_kind() == TokenKind::CloseBracket {
                    None
                } else {
                    Some(Box::new(self.parse_expression()))
                };
                let cb = self.base.expect(TokenKind::CloseBracket);
                Some(Box::new(CoverageBinsArraySizeSyntax {
                    open_bracket: ob,
                    expr: e,
                    close_bracket: cb,
                }))
            } else {
                None
            };
            let equals = self.base.expect(TokenKind::Equals);
            if in_cross
                && wildcard.is_empty()
                && size.is_none()
                && self.base.peek_kind() != TokenKind::DefaultKeyword
            {
                let expr = self.parse_bins_select_expr();
                let iff = self.parse_coverage_iff_clause();
                let semi = self.base.expect(TokenKind::Semicolon);
                return BinsSelectionSyntax {
                    attributes,
                    keyword,
                    name,
                    equals,
                    expr: Box::new(expr),
                    iff,
                    semi,
                }
                .into();
            }
            let initializer: SyntaxNode = if self.base.peek_kind() == TokenKind::DefaultKeyword {
                let default_keyword = self.base.consume();
                let sequence_keyword = self.base.consume_if_or_empty(TokenKind::SequenceKeyword);
                DefaultCoverageBinInitializerSyntax {
                    default_keyword,
                    sequence_keyword,
                }
                .into()
            } else if self.base.peek_kind() == TokenKind::OpenBrace {
                let ranges = self.parse_range_list();
                let with_clause = if self.base.peek_kind() == TokenKind::WithKeyword {
                    let with = self.base.consume();
                    let op = self.base.expect(TokenKind::OpenParenthesis);
                    let e = self.parse_expression();
                    let cp = self.base.expect(TokenKind::CloseParenthesis);
                    Some(Box::new(WithClauseSyntax {
                        with,
                        open_paren: op,
                        expr: Box::new(e),
                        close_paren: cp,
                    }))
                } else {
                    None
                };
                RangeCoverageBinInitializerSyntax {
                    ranges: Box::new(ranges),
                    with_clause,
                }
                .into()
            } else if self.base.peek_kind() == TokenKind::OpenParenthesis {
                self.parse_trans_list()
            } else if self.base.peek_kind() == TokenKind::Identifier
                && self.base.peek_kind_at(1) == TokenKind::WithKeyword
            {
                let id = self.base.consume();
                let with = self.base.consume();
                let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                let expr = self.parse_expression();
                let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                IdWithExprCoverageBinInitializerSyntax {
                    id,
                    with_clause: Box::new(WithClauseSyntax {
                        with,
                        open_paren,
                        expr: Box::new(expr),
                        close_paren,
                    }),
                }
                .into()
            } else {
                let e = self.parse_expression();
                ExpressionCoverageBinInitializerSyntax { expr: Box::new(e) }.into()
            };
            let iff = self.parse_coverage_iff_clause();
            let semi = self.base.expect(TokenKind::Semicolon);
            return CoverageBinsSyntax {
                attributes,
                wildcard,
                keyword,
                name,
                size,
                equals,
                initializer: Box::new(initializer),
                iff,
                semi,
            }
            .into();
        }
        let expr = self.parse_expression_or_assignment();
        let semi = self.base.expect(TokenKind::Semicolon);
        CoverageOptionSyntax {
            attributes,
            expr: Box::new(expr),
            semi,
        }
        .into()
    }

    // --- Assertions, Properties, Sequences, Checkers, Let ---

    fn parse_assertion_member(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
        label: Option<Box<NamedLabelSyntax>>,
    ) -> SyntaxNode {
        let stmt = self.parse_assertion_statement(label, SyntaxList::empty());
        match stmt {
            SyntaxNode::ConcurrentAssertionStatement(c) => ConcurrentAssertionMemberSyntax {
                attributes,
                statement: c,
            }
            .into(),
            SyntaxNode::ImmediateAssertionStatement(i) => ImmediateAssertionMemberSyntax {
                attributes,
                statement: i,
            }
            .into(),
            other => other,
        }
    }

    fn parse_assertion_item_port_list(&mut self) -> AssertionItemPortListSyntax {
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let mut ports = SeparatedSyntaxList::empty();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseParenthesis {
            let attributes = self.parse_attributes();
            let local = self.base.consume_if_or_empty(TokenKind::LocalKeyword);
            let direction = if SyntaxFacts::is_port_direction(self.base.peek_kind()) {
                self.base.consume()
            } else {
                Token::empty()
            };
            let data_type = self.parse_port_data_type();
            let name = self.base.expect(TokenKind::Identifier);
            let dimensions = self.parse_variable_dimensions();
            let default_value = if self.base.peek_kind() == TokenKind::Equals {
                let equals = self.base.consume();
                let expr = self.parse_property_expr();
                Some(Box::new(EqualsAssertionArgClauseSyntax {
                    equals,
                    expr: Box::new(expr),
                }))
            } else {
                None
            };
            ports.push_node(AssertionItemPortSyntax {
                attributes,
                local,
                direction,
                type_: Box::new(data_type),
                name,
                dimensions,
                default_value,
            });
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                ports.push_token(comma);
            } else {
                break;
            }
        }
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        AssertionItemPortListSyntax {
            open_paren,
            ports,
            close_paren,
        }
    }

    fn parse_property_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::PropertyKeyword);
        let name = self.base.expect(TokenKind::Identifier);
        let port_list = if self.base.peek_kind() == TokenKind::OpenParenthesis {
            Some(Box::new(self.parse_assertion_item_port_list()))
        } else {
            None
        };
        let semi = self.base.expect(TokenKind::Semicolon);
        let variables = self.parse_local_variable_declarations();
        let property_spec = self.parse_property_spec();
        let optional_semi = self.base.consume_if_or_empty(TokenKind::Semicolon);
        let end = self.base.expect(TokenKind::EndPropertyKeyword);
        let end_block_name = self.parse_named_block_clause();
        PropertyDeclarationSyntax {
            attributes,
            keyword,
            name,
            port_list,
            semi,
            variables,
            property_spec: Box::new(property_spec),
            optional_semi,
            end,
            end_block_name,
        }
        .into()
    }

    fn parse_sequence_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::SequenceKeyword);
        let name = self.base.expect(TokenKind::Identifier);
        let port_list = if self.base.peek_kind() == TokenKind::OpenParenthesis {
            Some(Box::new(self.parse_assertion_item_port_list()))
        } else {
            None
        };
        let semi = self.base.expect(TokenKind::Semicolon);
        let variables = self.parse_local_variable_declarations();
        let seq_expr = self.parse_sequence_expr();
        let optional_semi = self.base.consume_if_or_empty(TokenKind::Semicolon);
        let end = self.base.expect(TokenKind::EndSequenceKeyword);
        let end_block_name = self.parse_named_block_clause();
        SequenceDeclarationSyntax {
            attributes,
            keyword,
            name,
            port_list,
            semi,
            variables,
            seq_expr: Box::new(seq_expr),
            optional_semi,
            end,
            end_block_name,
        }
        .into()
    }

    fn parse_local_variable_declarations(&mut self) -> SyntaxList<LocalVariableDeclarationSyntax> {
        let mut vars = Vec::new();
        while self.is_variable_declaration() {
            let var = self.base.consume_if_or_empty(TokenKind::VarKeyword);
            let data_type = self.parse_data_type(false);
            let declarators = self.parse_declarators();
            let semi = self.base.expect(TokenKind::Semicolon);
            vars.push(LocalVariableDeclarationSyntax {
                attributes: SyntaxList::empty(),
                var,
                type_: Box::new(data_type),
                declarators,
                semi,
            });
        }
        SyntaxList::new(vars)
    }

    fn parse_checker_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::CheckerKeyword);
        let name = self.base.expect(TokenKind::Identifier);
        let port_list = if self.base.peek_kind() == TokenKind::OpenParenthesis {
            Some(Box::new(self.parse_assertion_item_port_list()))
        } else {
            None
        };
        let semi = self.base.expect(TokenKind::Semicolon);
        let mut members = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndCheckerKeyword {
            if self.base.peek_kind() == TokenKind::RandKeyword {
                let rand = self.base.consume();
                if let SyntaxNode::DataDeclaration(dd) =
                    self.parse_data_declaration(SyntaxList::empty())
                {
                    members.push(
                        CheckerDataDeclarationSyntax {
                            attributes: SyntaxList::empty(),
                            rand,
                            data: dd,
                        }
                        .into(),
                    );
                }
            } else if let Some(m) = self.parse_member() {
                members.push(m);
            } else {
                self.base.skip_token();
            }
        }
        let end = self.base.expect(TokenKind::EndCheckerKeyword);
        let end_block_name = self.parse_named_block_clause();
        CheckerDeclarationSyntax {
            attributes,
            keyword,
            name,
            port_list,
            semi,
            members: SyntaxList::new(members),
            end,
            end_block_name,
        }
        .into()
    }

    pub fn parse_let_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let let_ = self.base.expect(TokenKind::LetKeyword);
        let identifier = self.base.expect(TokenKind::Identifier);
        let port_list = if self.base.peek_kind() == TokenKind::OpenParenthesis {
            Some(Box::new(self.parse_assertion_item_port_list()))
        } else {
            None
        };
        let equals = self.base.expect(TokenKind::Equals);
        let expr = self.parse_expression();
        let semi = self.base.expect(TokenKind::Semicolon);
        LetDeclarationSyntax {
            attributes,
            let_,
            identifier,
            port_list,
            equals,
            expr: Box::new(expr),
            semi,
        }
        .into()
    }

    // --- Miscellaneous Members (DPI, Timeunits, Defparam, Specparam, Bind, Specify, UDP, Config, Extern, ElabTask) ---

    fn parse_dpi_import(&mut self, attributes: SyntaxList<AttributeInstanceSyntax>) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::ImportKeyword);
        let spec_string = self.base.expect(TokenKind::StringLiteral);
        let property = match self.base.peek_kind() {
            TokenKind::ContextKeyword | TokenKind::PureKeyword => self.base.consume(),
            _ => Token::empty(),
        };
        let (c_identifier, equals) = if self.base.peek_kind() == TokenKind::Identifier
            && self.base.peek_kind_at(1) == TokenKind::Equals
        {
            (self.base.consume(), self.base.consume())
        } else {
            (Token::empty(), Token::empty())
        };
        let method = self.parse_function_prototype();
        let semi = self.base.expect(TokenKind::Semicolon);
        DPIImportSyntax {
            attributes,
            keyword,
            spec_string,
            property,
            c_identifier,
            equals,
            method: Box::new(method),
            semi,
        }
        .into()
    }

    fn parse_dpi_export(&mut self, attributes: SyntaxList<AttributeInstanceSyntax>) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::ExportKeyword);
        let spec_string = self.base.expect(TokenKind::StringLiteral);
        let (c_identifier, equals) = if self.base.peek_kind() == TokenKind::Identifier
            && self.base.peek_kind_at(1) == TokenKind::Equals
        {
            (self.base.consume(), self.base.consume())
        } else {
            (Token::empty(), Token::empty())
        };
        let function_or_task = match self.base.peek_kind() {
            TokenKind::FunctionKeyword | TokenKind::TaskKeyword => self.base.consume(),
            _ => self.base.expect(TokenKind::FunctionKeyword),
        };
        let name = self.base.expect(TokenKind::Identifier);
        let semi = self.base.expect(TokenKind::Semicolon);
        DPIExportSyntax {
            attributes,
            keyword,
            spec_string,
            c_identifier,
            equals,
            function_or_task,
            name,
            semi,
        }
        .into()
    }

    fn parse_timeunits_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.consume();
        let time = self.base.expect(TokenKind::TimeLiteral);
        let divider = if self.base.peek_kind() == TokenKind::Slash {
            let divide = self.base.consume();
            let value = self.base.expect(TokenKind::TimeLiteral);
            Some(Box::new(DividerClauseSyntax { divide, value }))
        } else {
            None
        };
        let semi = self.base.expect(TokenKind::Semicolon);
        TimeUnitsDeclarationSyntax {
            attributes,
            keyword,
            time,
            divider,
            semi,
        }
        .into()
    }

    fn parse_defparam(&mut self, attributes: SyntaxList<AttributeInstanceSyntax>) -> SyntaxNode {
        let defparam = self.base.expect(TokenKind::DefParamKeyword);
        let mut assignments = SeparatedSyntaxList::empty();
        loop {
            let name = self.parse_name();
            let setter = self.parse_equals_value_clause_ex(true);
            assignments.push_node(DefParamAssignmentSyntax {
                name: Box::new(name),
                setter: Box::new(setter),
            });
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                assignments.push_token(comma);
            } else {
                break;
            }
        }
        let semi = self.base.expect(TokenKind::Semicolon);
        DefParamSyntax {
            attributes,
            defparam,
            assignments,
            semi,
        }
        .into()
    }

    fn parse_specparam_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let keyword = self.base.expect(TokenKind::SpecParamKeyword);
        let dimensions = self.parse_variable_dimensions();
        let implicit_type = ImplicitTypeSyntax {
            signing: Token::empty(),
            dimensions,
            placeholder: Token::empty(),
        };
        let mut declarators = SeparatedSyntaxList::empty();
        loop {
            let name = self.base.expect(TokenKind::Identifier);
            let equals = self.base.expect(TokenKind::Equals);
            let (open_paren, value1, comma_val, value2, close_paren) =
                if self.base.peek_kind() == TokenKind::OpenParenthesis {
                    // `(reject, error)` PATHPULSE$ tuple vs parenthesized expression
                    let op = self.base.consume();
                    let v1 = self.parse_min_typ_max_expression();
                    let (cv, v2) = if let Some(c) = self.base.consume_if(TokenKind::Comma) {
                        (c, Some(Box::new(self.parse_min_typ_max_expression())))
                    } else {
                        (Token::empty(), None)
                    };
                    let cp = self.base.expect(TokenKind::CloseParenthesis);
                    (op, v1, cv, v2, cp)
                } else {
                    (
                        Token::empty(),
                        self.parse_min_typ_max_expression(),
                        Token::empty(),
                        None,
                        Token::empty(),
                    )
                };
            declarators.push_node(SpecparamDeclaratorSyntax {
                name,
                equals,
                open_paren,
                value1: Box::new(value1),
                comma: comma_val,
                value2,
                close_paren,
            });
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                declarators.push_token(comma);
            } else {
                break;
            }
        }
        let semi = self.base.expect(TokenKind::Semicolon);
        SpecparamDeclarationSyntax {
            attributes,
            keyword,
            type_: Box::new(implicit_type),
            declarators,
            semi,
        }
        .into()
    }

    fn parse_bind_directive(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        self.meta.has_bind_directives = true;
        let bind = self.base.expect(TokenKind::BindKeyword);
        let target = self.parse_name();
        let target_instances = if self.base.peek_kind() == TokenKind::Colon {
            let colon = self.base.consume();
            let mut targets = SeparatedSyntaxList::empty();
            loop {
                targets.push_node(self.parse_name());
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    targets.push_token(comma);
                } else {
                    break;
                }
            }
            Some(Box::new(BindTargetListSyntax { colon, targets }))
        } else {
            None
        };
        let instantiation = if self.is_scoped_checker_instantiation(0) {
            self.parse_checker_instantiation(SyntaxList::empty()).into()
        } else {
            self.parse_hierarchy_instantiation(SyntaxList::empty())
        };
        BindDirectiveSyntax {
            attributes,
            bind,
            target: Box::new(target),
            target_instances,
            instantiation: Box::new(instantiation),
        }
        .into()
    }

    fn parse_specify_block(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let specify = self.base.expect(TokenKind::SpecifyKeyword);
        let mut items = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndSpecifyKeyword {
            let before = self.base.peek().location();
            match self.base.peek_kind() {
                TokenKind::SpecParamKeyword => {
                    items.push(self.parse_specparam_declaration(SyntaxList::empty()));
                }
                TokenKind::PulseStyleOnEventKeyword
                | TokenKind::PulseStyleOnDetectKeyword
                | TokenKind::ShowCancelledKeyword
                | TokenKind::NoShowCancelledKeyword => {
                    let keyword = self.base.consume();
                    let mut inputs = SeparatedSyntaxList::empty();
                    while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::Semicolon {
                        inputs.push_node(self.parse_name());
                        if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                            inputs.push_token(comma);
                        } else {
                            break;
                        }
                    }
                    let semi = self.base.expect(TokenKind::Semicolon);
                    items.push(
                        PulseStyleDeclarationSyntax {
                            attributes: SyntaxList::empty(),
                            keyword,
                            inputs,
                            semi,
                        }
                        .into(),
                    );
                }
                TokenKind::IfKeyword => {
                    let keyword = self.base.consume();
                    let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                    let predicate = self.parse_expression();
                    let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                    let path = self.parse_path_declaration();
                    items.push(
                        ConditionalPathDeclarationSyntax {
                            attributes: SyntaxList::empty(),
                            keyword,
                            open_paren,
                            predicate: Box::new(predicate),
                            close_paren,
                            path: Box::new(path),
                        }
                        .into(),
                    );
                }
                TokenKind::IfNoneKeyword => {
                    let keyword = self.base.consume();
                    let path = self.parse_path_declaration();
                    items.push(
                        IfNonePathDeclarationSyntax {
                            attributes: SyntaxList::empty(),
                            keyword,
                            path: Box::new(path),
                        }
                        .into(),
                    );
                }
                TokenKind::SystemIdentifier => {
                    let name = self.base.consume();
                    let open_paren = self.base.expect(TokenKind::OpenParenthesis);
                    let mut args = SeparatedSyntaxList::empty();
                    while !self.base.is_at_end()
                        && self.base.peek_kind() != TokenKind::CloseParenthesis
                    {
                        if self.base.peek_kind() == TokenKind::Comma {
                            args.push_node(
                                EmptyTimingCheckArgSyntax {
                                    placeholder: Token::empty(),
                                }
                                .into(),
                            );
                            args.push_token(self.base.consume());
                            continue;
                        }
                        let ak = self.base.peek_kind();
                        if matches!(
                            ak,
                            TokenKind::PosEdgeKeyword
                                | TokenKind::NegEdgeKeyword
                                | TokenKind::EdgeKeyword
                        ) {
                            let edge = self.base.consume();
                            let control_specifier = if ak == TokenKind::EdgeKeyword
                                && self.base.peek_kind() == TokenKind::OpenBracket
                            {
                                let open_bracket = self.base.consume();
                                let mut descriptors = SeparatedSyntaxList::empty();
                                while !self.base.is_at_end()
                                    && self.base.peek_kind() != TokenKind::CloseBracket
                                {
                                    let t1 = self.base.consume();
                                    let t2 = if !self.base.is_at_end()
                                        && !matches!(
                                            self.base.peek_kind(),
                                            TokenKind::Comma | TokenKind::CloseBracket
                                        )
                                    {
                                        self.base.consume()
                                    } else {
                                        Token::empty()
                                    };
                                    descriptors.push_node(EdgeDescriptorSyntax { t1, t2 });
                                    if let Some(c) = self.base.consume_if(TokenKind::Comma) {
                                        descriptors.push_token(c);
                                    } else {
                                        break;
                                    }
                                }
                                let close_bracket = self.base.expect(TokenKind::CloseBracket);
                                Some(Box::new(EdgeControlSpecifierSyntax {
                                    open_bracket,
                                    descriptors,
                                    close_bracket,
                                }))
                            } else {
                                None
                            };
                            let mut t_opts = ExprOptions::default();
                            t_opts.disallow_triple_and = true;
                            let terminal = self.parse_sub_expression(t_opts, 0);
                            let condition = if self.base.peek_kind() == TokenKind::TripleAnd {
                                let ta = self.base.consume();
                                let ce = self.parse_expression();
                                Some(Box::new(TimingCheckEventConditionSyntax {
                                    triple_and: ta,
                                    expr: Box::new(ce),
                                }))
                            } else {
                                None
                            };
                            args.push_node(
                                TimingCheckEventArgSyntax {
                                    edge,
                                    control_specifier,
                                    terminal: Box::new(terminal),
                                    condition,
                                }
                                .into(),
                            );
                        } else {
                            let mut t_opts = ExprOptions::default();
                            t_opts.allow_min_typ_max = true;
                            t_opts.disallow_triple_and = true;
                            let expr = self.parse_sub_expression(t_opts, 0);
                            if self.base.peek_kind() == TokenKind::TripleAnd {
                                let ta = self.base.consume();
                                let ce = self.parse_expression();
                                let cond = Some(Box::new(TimingCheckEventConditionSyntax {
                                    triple_and: ta,
                                    expr: Box::new(ce),
                                }));
                                args.push_node(
                                    TimingCheckEventArgSyntax {
                                        edge: Token::empty(),
                                        control_specifier: None,
                                        terminal: Box::new(expr),
                                        condition: cond,
                                    }
                                    .into(),
                                );
                            } else {
                                args.push_node(
                                    ExpressionTimingCheckArgSyntax {
                                        expr: Box::new(expr),
                                    }
                                    .into(),
                                );
                            }
                        }
                        if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                            args.push_token(comma);
                        } else {
                            break;
                        }
                    }
                    let close_paren = self.base.expect(TokenKind::CloseParenthesis);
                    let semi = self.base.expect(TokenKind::Semicolon);
                    items.push(
                        SystemTimingCheckSyntax {
                            attributes: SyntaxList::empty(),
                            name,
                            open_paren,
                            args,
                            close_paren,
                            semi,
                        }
                        .into(),
                    );
                }
                TokenKind::OpenParenthesis => {
                    items.push(self.parse_path_declaration().into());
                }
                _ => {
                    self.base.skip_token();
                }
            }
            if self.base.peek().location() == before {
                self.base.skip_token();
            }
        }
        let endspecify = self.base.expect(TokenKind::EndSpecifyKeyword);
        SpecifyBlockSyntax {
            attributes,
            specify,
            items: SyntaxList::new(items),
            endspecify,
        }
        .into()
    }

    fn parse_path_declaration(&mut self) -> PathDeclarationSyntax {
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        let edge_identifier = match self.base.peek_kind() {
            TokenKind::PosEdgeKeyword | TokenKind::NegEdgeKeyword | TokenKind::EdgeKeyword => {
                self.base.consume()
            }
            _ => Token::empty(),
        };
        let mut inputs = SeparatedSyntaxList::empty();
        loop {
            inputs.push_node(self.parse_name());
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                inputs.push_token(comma);
            } else {
                break;
            }
        }
        let polarity_operator = match self.base.peek_kind() {
            TokenKind::Plus | TokenKind::Minus => self.base.consume(),
            _ => Token::empty(),
        };
        let path_operator = match self.base.peek_kind() {
            TokenKind::EqualsArrow | TokenKind::StarArrow => self.base.consume(),
            _ => self.base.expect(TokenKind::EqualsArrow),
        };
        let suffix: SyntaxNode = if self.base.peek_kind() == TokenKind::OpenParenthesis {
            // IEEE 1800 §30.4.3 edge-sensitive path suffix: `(output_list [+|-] : data_source_expr)`
            let sop = self.base.consume();
            let mut outputs = SeparatedSyntaxList::empty();
            while !self.base.is_at_end()
                && !matches!(
                    self.base.peek_kind(),
                    TokenKind::CloseParenthesis
                        | TokenKind::Colon
                        | TokenKind::PlusColon
                        | TokenKind::MinusColon
                        | TokenKind::Plus
                        | TokenKind::Minus
                )
            {
                outputs.push_node(self.parse_name());
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    outputs.push_token(comma);
                } else {
                    break;
                }
            }
            let (s_pol, s_col) = if matches!(
                self.base.peek_kind(),
                TokenKind::PlusColon | TokenKind::MinusColon
            ) {
                (Token::empty(), self.base.consume())
            } else {
                let pol = if matches!(self.base.peek_kind(), TokenKind::Plus | TokenKind::Minus) {
                    self.base.consume()
                } else {
                    Token::empty()
                };
                let col = self.base.expect(TokenKind::Colon);
                (pol, col)
            };
            let data_expr = self.parse_expression();
            let scp = self.base.expect(TokenKind::CloseParenthesis);
            EdgeSensitivePathSuffixSyntax {
                open_paren: sop,
                outputs,
                polarity_operator: s_pol,
                colon: s_col,
                expr: Box::new(data_expr),
                close_paren: scp,
            }
            .into()
        } else {
            let mut outputs = SeparatedSyntaxList::empty();
            loop {
                outputs.push_node(self.parse_name());
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    outputs.push_token(comma);
                } else {
                    break;
                }
            }
            SimplePathSuffixSyntax { outputs }.into()
        };
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let desc = PathDescriptionSyntax {
            open_paren,
            edge_identifier,
            inputs,
            polarity_operator,
            path_operator,
            suffix: Box::new(suffix),
            close_paren,
        };
        let equals = self.base.expect(TokenKind::Equals);
        let (d_open, delays, d_close) = if self.base.peek_kind() == TokenKind::OpenParenthesis {
            let op = self.base.consume();
            let mut ds = SeparatedSyntaxList::empty();
            loop {
                ds.push_node(self.parse_min_typ_max_expression());
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    ds.push_token(comma);
                } else {
                    break;
                }
            }
            let cp = self.base.expect(TokenKind::CloseParenthesis);
            (op, ds, cp)
        } else {
            let mut ds = SeparatedSyntaxList::empty();
            loop {
                ds.push_node(self.parse_min_typ_max_expression());
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    ds.push_token(comma);
                } else {
                    break;
                }
            }
            (Token::empty(), ds, Token::empty())
        };
        let semi = self.base.expect(TokenKind::Semicolon);
        PathDeclarationSyntax {
            attributes: SyntaxList::empty(),
            desc: Box::new(desc),
            equals,
            open_paren: d_open,
            delays,
            close_paren: d_close,
            semi,
        }
    }

    fn parse_udp_port_list(&mut self) -> SyntaxNode {
        let open_paren = self.base.expect(TokenKind::OpenParenthesis);
        if self.base.peek_kind() == TokenKind::Dot
            && self.base.peek_kind_at(1) == TokenKind::Star
            && self.base.peek_kind_at(2) == TokenKind::CloseParenthesis
        {
            let dot = self.base.consume();
            let star = self.base.consume();
            let close_paren = self.base.consume();
            let semi = self.base.expect(TokenKind::Semicolon);
            return WildcardUdpPortListSyntax {
                open_paren,
                dot,
                star,
                close_paren,
                semi,
            }
            .into();
        }

        // Detect ANSI UDP port list: optional `(* ... *)` attributes followed by `output`/`input`/`reg`
        let mut idx = 0usize;
        while self.base.peek_kind_at(idx) == TokenKind::OpenParenthesis
            && self.base.peek_kind_at(idx + 1) == TokenKind::Star
        {
            let Some(after) = self.scan_balanced_parens(idx) else {
                break;
            };
            idx = after;
        }
        let first_k = self.base.peek_kind_at(idx);
        if matches!(
            first_k,
            TokenKind::OutputKeyword | TokenKind::InputKeyword | TokenKind::RegKeyword
        ) {
            let mut ports = SeparatedSyntaxList::empty();
            while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseParenthesis {
                let pattrs = self.parse_attributes();
                let pk = self.base.peek_kind();
                if matches!(pk, TokenKind::OutputKeyword | TokenKind::RegKeyword) {
                    let keyword = self.base.consume();
                    let reg = if keyword.kind == TokenKind::OutputKeyword {
                        self.base.consume_if_or_empty(TokenKind::RegKeyword)
                    } else {
                        Token::empty()
                    };
                    let pname = self.base.expect(TokenKind::Identifier);
                    let initializer = if self.base.peek_kind() == TokenKind::Equals {
                        Some(Box::new(self.parse_equals_value_clause()))
                    } else {
                        None
                    };
                    ports.push_node(
                        UdpOutputPortDeclSyntax {
                            attributes: pattrs,
                            keyword,
                            reg,
                            name: pname,
                            initializer,
                        }
                        .into(),
                    );
                } else {
                    let keyword = self.base.expect(TokenKind::InputKeyword);
                    let mut names = SeparatedSyntaxList::empty();
                    loop {
                        let id = self.base.expect(TokenKind::Identifier);
                        names.push_node(IdentifierNameSyntax { identifier: id });
                        if self.base.peek_kind() == TokenKind::Comma {
                            let nk = self.base.peek_kind_at(1);
                            if matches!(
                                nk,
                                TokenKind::InputKeyword
                                    | TokenKind::OutputKeyword
                                    | TokenKind::RegKeyword
                            ) || (nk == TokenKind::OpenParenthesis
                                && self.base.peek_kind_at(2) == TokenKind::Star)
                            {
                                break;
                            }
                            names.push_token(self.base.consume());
                        } else {
                            break;
                        }
                    }
                    ports.push_node(
                        UdpInputPortDeclSyntax {
                            attributes: pattrs,
                            keyword,
                            names,
                        }
                        .into(),
                    );
                }
                if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                    ports.push_token(comma);
                } else {
                    break;
                }
            }
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            let semi = self.base.expect(TokenKind::Semicolon);
            return AnsiUdpPortListSyntax {
                open_paren,
                ports,
                close_paren,
                semi,
            }
            .into();
        }

        let mut ports = SeparatedSyntaxList::empty();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::CloseParenthesis {
            let id = self.base.expect(TokenKind::Identifier);
            ports.push_node(IdentifierNameSyntax { identifier: id });
            if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                ports.push_token(comma);
            } else {
                break;
            }
        }
        let close_paren = self.base.expect(TokenKind::CloseParenthesis);
        let semi = self.base.expect(TokenKind::Semicolon);
        NonAnsiUdpPortListSyntax {
            open_paren,
            ports,
            close_paren,
            semi,
        }
        .into()
    }

    fn parse_udp_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let primitive = self.base.expect(TokenKind::PrimitiveKeyword);
        let name = self.base.expect(TokenKind::Identifier);
        let port_list = self.parse_udp_port_list();

        let mut port_decls = SeparatedSyntaxList::empty();
        while !self.base.is_at_end() {
            let mut idx = 0usize;
            while self.base.peek_kind_at(idx) == TokenKind::OpenParenthesis
                && self.base.peek_kind_at(idx + 1) == TokenKind::Star
            {
                let Some(after) = self.scan_balanced_parens(idx) else {
                    break;
                };
                idx = after;
            }
            let pk = self.base.peek_kind_at(idx);
            if !matches!(
                pk,
                TokenKind::OutputKeyword | TokenKind::InputKeyword | TokenKind::RegKeyword
            ) {
                break;
            }
            let pattrs = self.parse_attributes();
            let kw = self.base.consume();
            if kw.kind == TokenKind::OutputKeyword || kw.kind == TokenKind::RegKeyword {
                let reg = if kw.kind == TokenKind::OutputKeyword {
                    self.base.consume_if_or_empty(TokenKind::RegKeyword)
                } else {
                    Token::empty()
                };
                let pname = self.base.expect(TokenKind::Identifier);
                let initializer = if self.base.peek_kind() == TokenKind::Equals {
                    Some(Box::new(self.parse_equals_value_clause()))
                } else {
                    None
                };
                let s = self.base.expect(TokenKind::Semicolon);
                port_decls.push_node(
                    UdpOutputPortDeclSyntax {
                        attributes: pattrs,
                        keyword: kw,
                        reg,
                        name: pname,
                        initializer,
                    }
                    .into(),
                );
                port_decls.push_token(s);
            } else {
                let mut names = SeparatedSyntaxList::empty();
                loop {
                    let id = self.base.expect(TokenKind::Identifier);
                    names.push_node(IdentifierNameSyntax { identifier: id });
                    if let Some(comma) = self.base.consume_if(TokenKind::Comma) {
                        names.push_token(comma);
                    } else {
                        break;
                    }
                }
                let s = self.base.expect(TokenKind::Semicolon);
                port_decls.push_node(
                    UdpInputPortDeclSyntax {
                        attributes: pattrs,
                        keyword: kw,
                        names,
                    }
                    .into(),
                );
                port_decls.push_token(s);
            }
        }

        let initial_stmt = if self.base.peek_kind() == TokenKind::InitialKeyword {
            let initial = self.base.consume();
            let iname = self.base.expect(TokenKind::Identifier);
            let equals = self.base.expect(TokenKind::Equals);
            let value = self.parse_expression();
            let s = self.base.expect(TokenKind::Semicolon);
            Some(Box::new(UdpInitialStmtSyntax {
                initial,
                name: iname,
                equals,
                value: Box::new(value),
                semi: s,
            }))
        } else {
            None
        };

        let table = self.base.expect(TokenKind::TableKeyword);
        let mut entries = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndTableKeyword {
            let mut inputs = Vec::new();
            while !self.base.is_at_end()
                && !matches!(
                    self.base.peek_kind(),
                    TokenKind::Colon | TokenKind::Semicolon | TokenKind::EndTableKeyword
                )
            {
                inputs.push(self.parse_udp_field());
            }
            let colon1 = self.base.expect(TokenKind::Colon);
            let field1 = if !matches!(
                self.base.peek_kind(),
                TokenKind::Colon | TokenKind::Semicolon | TokenKind::EndTableKeyword
            ) {
                Some(Box::new(self.parse_udp_field()))
            } else {
                None
            };
            let (current, colon2, next) = if self.base.peek_kind() == TokenKind::Colon {
                let c2 = self.base.consume();
                let nf = Some(Box::new(self.parse_udp_field()));
                (field1, c2, nf)
            } else {
                (None, Token::empty(), field1)
            };
            let s = self.base.expect(TokenKind::Semicolon);
            entries.push(UdpEntrySyntax {
                inputs: SyntaxList::new(inputs),
                colon1,
                current,
                colon2,
                next,
                semi: s,
            });
        }
        let endtable = self.base.expect(TokenKind::EndTableKeyword);
        let body = UdpBodySyntax {
            port_decls,
            initial_stmt,
            table,
            entries: SyntaxList::new(entries),
            endtable,
        };
        let endprimitive = self.base.expect(TokenKind::EndPrimitiveKeyword);
        let end_block_name = self.parse_named_block_clause();
        UdpDeclarationSyntax {
            attributes,
            primitive,
            name,
            port_list: Box::new(port_list),
            body: Box::new(body),
            endprimitive,
            end_block_name,
        }
        .into()
    }

    fn parse_udp_field(&mut self) -> SyntaxNode {
        if self.base.peek_kind() == TokenKind::OpenParenthesis {
            let open_paren = self.base.consume();
            let first = self.base.consume();
            let second = if self.base.peek_kind() != TokenKind::CloseParenthesis {
                self.base.consume()
            } else {
                Token::empty()
            };
            let close_paren = self.base.expect(TokenKind::CloseParenthesis);
            UdpEdgeFieldSyntax {
                open_paren,
                first,
                second,
                close_paren,
            }
            .into()
        } else {
            let field = self.base.consume();
            UdpSimpleFieldSyntax { field }.into()
        }
    }

    fn parse_config_declaration(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        self.meta.has_config_blocks = true;
        let config = self.base.expect(TokenKind::ConfigKeyword);
        let name = self.base.expect(TokenKind::Identifier);
        let semi1 = self.base.expect(TokenKind::Semicolon);
        let mut localparams = Vec::new();
        while self.base.peek_kind() == TokenKind::LocalParamKeyword {
            if let SyntaxNode::ParameterDeclarationStatement(p) =
                self.parse_parameter_declaration_statement(SyntaxList::empty())
            {
                localparams.push(*p);
            }
        }
        let design = self.base.expect(TokenKind::DesignKeyword);
        let mut top_cells = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::Semicolon {
            top_cells.push(self.parse_config_cell_id());
        }
        let semi2 = self.base.expect(TokenKind::Semicolon);
        let mut rules = Vec::new();
        while !self.base.is_at_end() && self.base.peek_kind() != TokenKind::EndConfigKeyword {
            match self.base.peek_kind() {
                TokenKind::DefaultKeyword => {
                    let default_keyword = self.base.consume();
                    let liblist = self.parse_config_liblist();
                    let s = self.base.expect(TokenKind::Semicolon);
                    rules.push(
                        DefaultConfigRuleSyntax {
                            default_keyword,
                            liblist: Box::new(liblist),
                            semi: s,
                        }
                        .into(),
                    );
                }
                TokenKind::CellKeyword => {
                    let cell = self.base.consume();
                    let cname = self.parse_config_cell_id();
                    let rule_clause = self.parse_config_rule_clause();
                    let s = self.base.expect(TokenKind::Semicolon);
                    rules.push(
                        CellConfigRuleSyntax {
                            cell,
                            name: Box::new(cname),
                            rule_clause: Box::new(rule_clause),
                            semi: s,
                        }
                        .into(),
                    );
                }
                TokenKind::InstanceKeyword => {
                    let instance = self.base.consume();
                    let top_module = self.base.expect(TokenKind::Identifier);
                    let mut instance_names = Vec::new();
                    while self.base.peek_kind() == TokenKind::Dot {
                        let dot = self.base.consume();
                        let iname = self.base.expect(TokenKind::Identifier);
                        instance_names.push(ConfigInstanceIdentifierSyntax { dot, name: iname });
                    }
                    let rule_clause = self.parse_config_rule_clause();
                    let s = self.base.expect(TokenKind::Semicolon);
                    rules.push(
                        InstanceConfigRuleSyntax {
                            instance,
                            top_module,
                            instance_names: SyntaxList::new(instance_names),
                            rule_clause: Box::new(rule_clause),
                            semi: s,
                        }
                        .into(),
                    );
                }
                _ => {
                    self.base.skip_token();
                }
            }
        }
        let endconfig = self.base.expect(TokenKind::EndConfigKeyword);
        let block_name = self.parse_named_block_clause();
        ConfigDeclarationSyntax {
            attributes,
            config,
            name,
            semi1,
            localparams: SyntaxList::new(localparams),
            design,
            top_cells: SyntaxList::new(top_cells),
            semi2,
            rules: SyntaxList::new(rules),
            endconfig,
            block_name,
        }
        .into()
    }

    fn parse_config_cell_id(&mut self) -> ConfigCellIdentifierSyntax {
        let first = self.base.expect(TokenKind::Identifier);
        if self.base.peek_kind() == TokenKind::Dot {
            let dot = self.base.consume();
            let cell = self.base.expect(TokenKind::Identifier);
            ConfigCellIdentifierSyntax {
                library: first,
                dot,
                cell,
            }
        } else {
            ConfigCellIdentifierSyntax {
                library: Token::empty(),
                dot: Token::empty(),
                cell: first,
            }
        }
    }

    fn parse_config_liblist(&mut self) -> ConfigLiblistSyntax {
        let liblist = self.base.expect(TokenKind::LibListKeyword);
        let mut libraries = Vec::new();
        while self.base.peek_kind() == TokenKind::Identifier {
            libraries.push(self.base.consume());
        }
        ConfigLiblistSyntax { liblist, libraries }
    }

    fn parse_config_rule_clause(&mut self) -> SyntaxNode {
        if self.base.peek_kind() == TokenKind::UseKeyword {
            let use_ = self.base.consume();
            let name = if self.base.peek_kind() == TokenKind::Identifier {
                Some(Box::new(self.parse_config_cell_id()))
            } else {
                None
            };
            let param_assignments = if self.base.peek_kind() == TokenKind::Hash {
                Some(Box::new(self.parse_parameter_value_assignment()))
            } else {
                None
            };
            let (colon, config) = if self.base.peek_kind() == TokenKind::Colon {
                (self.base.consume(), self.base.expect(TokenKind::ConfigKeyword))
            } else {
                (Token::empty(), Token::empty())
            };
            ConfigUseClauseSyntax {
                use_,
                name,
                param_assignments,
                colon,
                config,
            }
            .into()
        } else {
            self.parse_config_liblist().into()
        }
    }

    fn parse_extern_member(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let extern_keyword = self.base.expect(TokenKind::ExternKeyword);
        let actual_attributes = self.parse_attributes();
        match self.base.peek_kind() {
            TokenKind::ModuleKeyword
            | TokenKind::MacromoduleKeyword
            | TokenKind::InterfaceKeyword
            | TokenKind::ProgramKeyword => {
                let header = self.parse_module_header();
                ExternModuleDeclSyntax {
                    attributes,
                    extern_keyword,
                    actual_attributes,
                    header: Box::new(header),
                }
                .into()
            }
            TokenKind::PrimitiveKeyword => {
                let primitive = self.base.consume();
                let name = self.base.expect(TokenKind::Identifier);
                let port_list = self.parse_udp_port_list();
                ExternUdpDeclSyntax {
                    attributes,
                    extern_keyword,
                    actual_attributes,
                    primitive,
                    name,
                    port_list: Box::new(port_list),
                }
                .into()
            }
            TokenKind::ForkJoinKeyword | TokenKind::FunctionKeyword | TokenKind::TaskKeyword => {
                let fork_join = self.base.consume_if_or_empty(TokenKind::ForkJoinKeyword);
                let prototype = self.parse_function_prototype();
                let semi = self.base.expect(TokenKind::Semicolon);
                ExternInterfaceMethodSyntax {
                    attributes,
                    extern_keyword,
                    fork_join,
                    prototype: Box::new(prototype),
                    semi,
                }
                .into()
            }
            _ => {
                let semi = self.base.expect(TokenKind::Semicolon);
                EmptyMemberSyntax {
                    attributes,
                    qualifiers: vec![extern_keyword],
                    semi,
                }
                .into()
            }
        }
    }

    fn parse_elab_system_task(
        &mut self,
        attributes: SyntaxList<AttributeInstanceSyntax>,
    ) -> SyntaxNode {
        let name = self.base.expect(TokenKind::SystemIdentifier);
        let arguments = if self.base.peek_kind() == TokenKind::OpenParenthesis {
            Some(Box::new(self.parse_argument_list()))
        } else {
            None
        };
        let semi = self.base.expect(TokenKind::Semicolon);
        ElabSystemTaskSyntax {
            attributes,
            name,
            arguments,
            semi,
        }
        .into()
    }
}
