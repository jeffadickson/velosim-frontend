#pragma once

#include "slang/parsing/token_kind.g.hpp"
#include "slang/syntax/syntax_kind.g.hpp"

namespace slang::syntax {

struct SyntaxFacts {
    static SyntaxKind get_unary_prefix_expression(parsing::TokenKind kind) noexcept;
    static SyntaxKind get_unary_postfix_expression(parsing::TokenKind kind) noexcept;
    static SyntaxKind get_literal_expression(parsing::TokenKind kind) noexcept;
    static SyntaxKind get_binary_expression(parsing::TokenKind kind) noexcept;
    static SyntaxKind get_binary_sequence_expr(parsing::TokenKind kind) noexcept;
    static SyntaxKind get_binary_property_expr(parsing::TokenKind kind) noexcept;
    static SyntaxKind get_keyword_name_expression(parsing::TokenKind kind) noexcept;
    static int get_precedence(SyntaxKind kind) noexcept;
    static bool is_right_associative(SyntaxKind kind) noexcept;
    static bool is_possible_data_type(parsing::TokenKind kind) noexcept;
    static bool is_possible_expression(parsing::TokenKind kind) noexcept;
    static bool is_possible_statement(parsing::TokenKind kind) noexcept;
    static SyntaxKind get_integer_type(parsing::TokenKind kind) noexcept;
    static SyntaxKind get_keyword_type(parsing::TokenKind kind) noexcept;
    static SyntaxKind get_procedural_block_kind(parsing::TokenKind kind) noexcept;
    static SyntaxKind get_module_header_kind(parsing::TokenKind kind) noexcept;
    static SyntaxKind get_module_declaration_kind(parsing::TokenKind kind) noexcept;
    static parsing::TokenKind get_module_end_kind(parsing::TokenKind kind) noexcept;
    static bool is_net_type(parsing::TokenKind kind) noexcept;
    static bool is_port_direction(parsing::TokenKind kind) noexcept;
    static bool is_possible_modport_port(parsing::TokenKind kind) noexcept;
    static bool is_possible_vector_digit(parsing::TokenKind kind) noexcept;
    static bool is_end_keyword(parsing::TokenKind kind) noexcept;
    static bool is_declaration_modifier(parsing::TokenKind kind) noexcept;
    static bool is_lifetime_modifier(parsing::TokenKind kind) noexcept;
    static bool is_member_qualifier(parsing::TokenKind kind) noexcept;
    static bool is_drive_strength(parsing::TokenKind kind) noexcept;
    static bool is_charge_strength(parsing::TokenKind kind) noexcept;
    static bool is_gate_type(parsing::TokenKind kind) noexcept;
    static bool is_possible_delay_or_event_control(parsing::TokenKind kind) noexcept;
    static bool is_possible_pattern(parsing::TokenKind kind) noexcept;
    static bool is_assignment_operator(SyntaxKind kind) noexcept;
    static bool is_end_of_attribute(parsing::TokenKind kind) noexcept;
};

} // namespace slang::syntax
