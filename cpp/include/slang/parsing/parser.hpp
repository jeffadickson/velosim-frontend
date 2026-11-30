#pragma once

#include <cstddef>
#include <cstdint>
#include <functional>
#include <optional>
#include <vector>

#include "slang/parsing/parser_base.hpp"
#include "slang/parsing/parser_metadata.hpp"
#include "slang/syntax/all_syntax.g.hpp"
#include "slang/syntax/syntax_tree.hpp"

namespace slang::parsing {

struct ExprOptions {
    bool allow_assignment = false;
    bool allow_min_typ_max = false;
    bool in_sequence = false;
    bool disallow_less_than_equals = false;
    bool in_constraint = false;
    bool disallow_triple_and = false;
};

enum class NameOptions : uint8_t {
    None,
    ExpectingExpression,
    IsType,
    NoClassScope,
    Foreach,
};

/// Recursive-descent SystemVerilog parser allocating zero-vtable CST nodes in an Arena.
class Parser {
public:
    Parser(Preprocessor& preprocessor, ParserOptions options = {})
        : base_(preprocessor, options.max_recursion_depth), options_(options) {}

    ParserBase& base() noexcept { return base_; }
    const ParserOptions& options() const noexcept { return options_; }
    ParserMetadata& meta() noexcept { return meta_; }
    const ParserMetadata& meta() const noexcept { return meta_; }

    syntax::CompilationUnitSyntax* parse_compilation_unit();

    // --- Core / Types / Names (parser.cpp) ---
    syntax::SyntaxList<syntax::AttributeInstanceSyntax> parse_attributes();
    syntax::EqualsValueClauseSyntax* parse_equals_value_clause(bool allow_min_typ_max = false);
    syntax::NamedBlockClauseSyntax* parse_named_block_clause();
    syntax::NamedLabelSyntax* parse_named_label();
    syntax::DeclaratorSyntax* parse_declarator(bool allow_min_typ_max = false);
    syntax::SeparatedSyntaxList<syntax::DeclaratorSyntax> parse_declarators(bool allow_min_typ_max = false);
    syntax::SyntaxList<syntax::VariableDimensionSyntax> parse_variable_dimensions();
    syntax::VariableDimensionSyntax* parse_variable_dimension();
    syntax::DimensionSpecifierSyntax* parse_dimension_specifier();
    syntax::ElementSelectSyntax* parse_element_select();
    syntax::SelectorSyntax* parse_selector();
    syntax::NameSyntax* parse_name(NameOptions opts = NameOptions::None);
    syntax::NameSyntax* parse_name_primary(NameOptions opts);
    syntax::ParameterValueAssignmentSyntax* parse_parameter_value_assignment();
    syntax::DataTypeSyntax* parse_data_type(bool allow_implicit);
    Token consume_signing();
    syntax::TypeReferenceSyntax* parse_type_reference();
    syntax::DriveStrengthSyntax* parse_drive_strength();
    syntax::NetStrengthSyntax* parse_net_strength();
    syntax::TimingControlSyntax* parse_delay3();
    syntax::ExpressionSyntax* parse_delay_value();
    std::optional<size_t> scan_qualified_name(size_t idx);
    std::optional<size_t> scan_balanced_parens(size_t idx);
    size_t scan_dimensions(size_t idx);
    bool is_hierarchy_instantiation(size_t start_idx);
    bool is_scoped_checker_instantiation(size_t start_idx);
    bool is_variable_declaration();

    // --- Expressions & SVA (parser_expressions.cpp) ---
    syntax::ExpressionSyntax* parse_expression();
    syntax::ExpressionSyntax* parse_expression_or_assignment();
    syntax::ExpressionSyntax* parse_min_typ_max_expression();
    syntax::ExpressionSyntax* parse_sub_expression(ExprOptions opts, int min_prec);
    syntax::AssignmentPatternSyntax* parse_assignment_pattern();
    syntax::ParenthesizedExpressionSyntax* parse_parenthesized_expression();
    syntax::ArgumentListSyntax* parse_argument_list();
    syntax::SeparatedSyntaxList<syntax::ExpressionSyntax> parse_expression_list(TokenKind end_kind);
    syntax::RangeListSyntax* parse_range_list();
    syntax::ExpressionSyntax* parse_value_range_element();
    syntax::DistConstraintListSyntax* parse_dist_constraint_list();
    syntax::ConditionalPredicateSyntax* parse_conditional_predicate();
    syntax::MatchesClauseSyntax* parse_matches_clause();
    syntax::PatternSyntax* parse_pattern();
    syntax::TimingControlSyntax* parse_timing_control();
    syntax::TimingControlSyntax* parse_event_control();
    syntax::EventExpressionSyntax* parse_event_expression();
    syntax::PropertySpecSyntax* parse_property_spec();
    syntax::PropertyExprSyntax* parse_property_expr();
    syntax::SequenceExprSyntax* parse_sequence_expr();

    // --- Statements (parser_statements.cpp) ---
    syntax::StatementSyntax* parse_statement();
    syntax::SyntaxList<syntax::SyntaxNode> parse_block_items(bool (*is_end)(TokenKind));
    syntax::ForeachLoopListSyntax* parse_foreach_loop_list();
    syntax::ActionBlockSyntax* parse_action_block();
    syntax::StatementSyntax* parse_assertion_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::ExpressionSyntax* parse_expression_no_lte();

    // --- Members & Declarations (parser_members.cpp) ---
    syntax::MemberSyntax* parse_member();
    syntax::ModuleHeaderSyntax* parse_module_header();
    syntax::ParameterPortListSyntax* parse_parameter_port_list();
    syntax::AnsiPortListSyntax* parse_ansi_port_list();
    syntax::DotMemberClauseSyntax* parse_dot_member_clause();
    syntax::ParameterDeclarationStatementSyntax* parse_parameter_declaration_statement(
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::DataDeclarationSyntax* parse_data_declaration(
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::MemberSyntax* parse_typedef_declaration(
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::PackageImportDeclarationSyntax* parse_package_import_declaration(
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::FunctionPrototypeSyntax* parse_function_prototype();
    syntax::FunctionPortListSyntax* parse_function_port_list();
    syntax::MemberSyntax* parse_constraint_declaration(
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes,
        syntax::TokenList qualifiers);
    syntax::ConstraintBlockSyntax* parse_constraint_block();
    syntax::LetDeclarationSyntax* parse_let_declaration(
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);

private:
    // Arena construction helpers
    template<typename T, typename... Args>
    T* make(Args&&... args) {
        return base_.arena().emplace<T>(std::forward<Args>(args)...);
    }

    template<typename T>
    syntax::SyntaxList<T> make_list(const std::vector<T*>& vec) {
        if (vec.empty()) return syntax::SyntaxList<T>::empty_list();
        return syntax::SyntaxList<T>(base_.arena().copy_span(std::span<T* const>(vec.data(), vec.size())));
    }

    template<typename T>
    syntax::SyntaxList<T> make_single_list(T* item) {
        return syntax::SyntaxList<T>(base_.arena().copy_span(std::span<T* const>(&item, 1)));
    }

    template<typename T>
    syntax::SeparatedSyntaxList<T> make_sep_list(const std::vector<syntax::SyntaxElement<T>>& vec) {
        if (vec.empty()) return syntax::SeparatedSyntaxList<T>::empty_list();
        return syntax::SeparatedSyntaxList<T>(base_.arena().copy_vec(vec));
    }

    template<typename T>
    syntax::SeparatedSyntaxList<T> make_single_sep_list(T* item) {
        syntax::SyntaxElement<T> el(item);
        return syntax::SeparatedSyntaxList<T>(base_.arena().copy_span(std::span<const syntax::SyntaxElement<T>>(&el, 1)));
    }

    syntax::TokenList make_token_list(const std::vector<Token>& vec) {
        if (vec.empty()) return syntax::TokenList::empty_list();
        return syntax::TokenList(base_.arena().copy_vec(vec));
    }

    // Core private helpers
    bool is_associative_dimension_type();
    bool is_class_specialization_ahead();
    bool is_final_foreach_bracket();
    syntax::ExpressionSyntax* parse_param_value_expr();
    bool is_explicit_data_type_arg();
    syntax::StructUnionTypeSyntax* parse_struct_union_type();
    syntax::EnumTypeSyntax* parse_enum_type();
    syntax::VirtualInterfaceTypeSyntax* parse_virtual_interface_type();
    syntax::LiteralExpressionSyntax* make_literal(const Token& tok);

    // Expression private helpers
    syntax::ExpressionSyntax* parse_prefix_expression(ExprOptions opts);
    syntax::ExpressionSyntax* parse_primary_expression();
    syntax::ExpressionSyntax* parse_postfix_expression(syntax::ExpressionSyntax* expr, ExprOptions opts);
    syntax::IntegerVectorExpressionSyntax* parse_integer_vector_literal(const Token& size);
    syntax::PrimaryExpressionSyntax* parse_concatenation_or_streaming();
    syntax::ExpressionSyntax* parse_new_expression(syntax::NameSyntax* scoped);
    syntax::DistWeightSyntax* parse_dist_weight();
    syntax::ConditionalPredicateSyntax* parse_conditional_predicate_rest(syntax::ExpressionSyntax* first);
    syntax::StructurePatternSyntax* parse_structure_pattern();
    syntax::EventExpressionSyntax* parse_primary_event_expression();
    syntax::EventExpressionSyntax* parse_event_expression_no_comma();
    syntax::PropertyExprSyntax* parse_property_sub_expr(int min_prec);
    syntax::PropertyExprSyntax* parse_property_prefix();
    syntax::SequenceExprSyntax* parse_sequence_sub_expr(int min_prec);
    syntax::SequenceExprSyntax* parse_sequence_delayed();
    syntax::DelayedSequenceElementSyntax* parse_delayed_sequence_element();
    syntax::SequenceExprSyntax* parse_sequence_primary();
    syntax::SequenceMatchListSyntax* parse_sequence_match_list();
    syntax::SequenceRepetitionSyntax* parse_sequence_repetition();
    bool is_parenthesized_property_expr(size_t start_idx = 0);
    bool is_parenthesized_sequence_expr();
    bool is_parenthesized_event_expr(bool in_event_control = true);
    bool is_property_expr_start_at(size_t idx);

    // Statement private helpers
    syntax::StatementSyntax* parse_statement_inner(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::ReturnStatementSyntax* parse_return_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::ProceduralAssignStatementSyntax* parse_procedural_assign_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::ProceduralDeassignStatementSyntax* parse_procedural_deassign_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::EventTriggerStatementSyntax* parse_event_trigger_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::SyntaxNode* parse_block_item();
    syntax::BlockStatementSyntax* parse_block_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes,
        bool is_sequential);
    syntax::ConditionalStatementSyntax* parse_conditional_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes,
        const Token& unique_or_priority);
    syntax::CaseStatementSyntax* parse_case_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes,
        const Token& unique_or_priority);
    syntax::ForLoopStatementSyntax* parse_for_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    bool is_for_var_decl();
    syntax::ForeachLoopStatementSyntax* parse_foreach_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::LoopStatementSyntax* parse_loop_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::DoWhileStatementSyntax* parse_do_while_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::StatementSyntax* parse_disable_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::StatementSyntax* parse_wait_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::WaitOrderStatementSyntax* parse_wait_order_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::RandCaseStatementSyntax* parse_rand_case_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::RandSequenceStatementSyntax* parse_rand_sequence_statement(
        syntax::NamedLabelSyntax* label,
        syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::RsProdSyntax* parse_rs_prod();
    syntax::RsProdItemSyntax* parse_rs_prod_item();
    syntax::RsCodeBlockSyntax* parse_rs_code_block();
    syntax::ExpressionSyntax* parse_rs_weight();

    // Member private helpers
    syntax::MemberSyntax* parse_member_inner(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::ModuleDeclarationSyntax* parse_module_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::PortListSyntax* parse_port_list();
    bool is_ansi_port_list();
    syntax::MemberSyntax* parse_ansi_port(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::PortHeaderSyntax* parse_port_header(bool is_ansi);
    syntax::DataTypeSyntax* parse_port_data_type();
    syntax::NonAnsiPortListSyntax* parse_non_ansi_port_list();
    syntax::PortExpressionSyntax* parse_port_expression();
    syntax::PortReferenceSyntax* parse_port_reference();
    syntax::AnonymousProgramSyntax* parse_anonymous_program(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::ParameterDeclarationBaseSyntax* parse_parameter_declaration(bool in_port_list, bool& in_type_param);
    syntax::NetDeclarationSyntax* parse_net_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::MemberSyntax* try_parse_forward_typedef(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes, const Token& typedef_kw);
    syntax::ForwardTypeRestrictionSyntax* parse_forward_type_restriction();
    syntax::NetTypeDeclarationSyntax* parse_net_type_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::PortDeclarationSyntax* parse_port_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::MemberSyntax* parse_package_export_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::SeparatedSyntaxList<syntax::PackageImportItemSyntax> parse_package_import_items();
    syntax::ContinuousAssignSyntax* parse_continuous_assign(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::NetAliasSyntax* parse_net_alias(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::ProceduralBlockSyntax* parse_procedural_block(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::GenvarDeclarationSyntax* parse_genvar_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::GenerateRegionSyntax* parse_generate_region(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::GenerateBlockSyntax* parse_generate_block(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes, syntax::NamedLabelSyntax* label);
    syntax::LoopGenerateSyntax* parse_loop_generate(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::IfGenerateSyntax* parse_if_generate(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::CaseGenerateSyntax* parse_case_generate(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::MemberSyntax* parse_generate_item();
    syntax::HierarchyInstantiationSyntax* parse_hierarchy_instantiation(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::CheckerInstantiationSyntax* parse_checker_instantiation(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::PrimitiveInstantiationSyntax* parse_primitive_instantiation(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::SeparatedSyntaxList<syntax::HierarchicalInstanceSyntax> parse_hierarchical_instances();
    syntax::SeparatedSyntaxList<syntax::PortConnectionSyntax> parse_port_connections();
    syntax::FunctionDeclarationSyntax* parse_function_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    bool is_function_name_without_return_type();
    syntax::ClassDeclarationSyntax* parse_class_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::MemberSyntax* parse_class_item();
    syntax::ConstraintItemSyntax* parse_constraint_item();
    syntax::ModportDeclarationSyntax* parse_modport_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::ClockingDeclarationSyntax* parse_clocking_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::ClockingDirectionSyntax* parse_clocking_direction();
    syntax::ClockingSkewSyntax* parse_clocking_skew();
    syntax::CovergroupDeclarationSyntax* parse_covergroup_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::CoverpointSyntax* parse_coverpoint(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes, syntax::DataTypeSyntax* dt, syntax::NamedLabelSyntax* label);
    syntax::CoverCrossSyntax* parse_cover_cross(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes, syntax::NamedLabelSyntax* label);
    syntax::CoverageIffClauseSyntax* parse_coverage_iff_clause();
    syntax::MemberSyntax* parse_coverage_bins_or_option(bool in_cross = false);
    syntax::BinsSelectExpressionSyntax* parse_bins_select_expr();
    syntax::BinsSelectExpressionSyntax* parse_bins_select_primary();
    syntax::TransListCoverageBinInitializerSyntax* parse_trans_list();
    syntax::MemberSyntax* parse_assertion_member(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes, syntax::NamedLabelSyntax* label);
    syntax::AssertionItemPortListSyntax* parse_assertion_item_port_list();
    syntax::PropertyDeclarationSyntax* parse_property_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::SequenceDeclarationSyntax* parse_sequence_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::SyntaxList<syntax::LocalVariableDeclarationSyntax> parse_local_variable_declarations();
    syntax::CheckerDeclarationSyntax* parse_checker_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::DPIImportSyntax* parse_dpi_import(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::DPIExportSyntax* parse_dpi_export(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::TimeUnitsDeclarationSyntax* parse_time_units_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::DefParamSyntax* parse_defparam(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::SpecparamDeclarationSyntax* parse_specparam_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::BindDirectiveSyntax* parse_bind_directive(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::SpecifyBlockSyntax* parse_specify_block(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::PathDeclarationSyntax* parse_path_declaration();
    syntax::UdpDeclarationSyntax* parse_udp_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::UdpPortListSyntax* parse_udp_port_list();
    syntax::UdpFieldBaseSyntax* parse_udp_field();
    syntax::ConfigDeclarationSyntax* parse_config_declaration(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::ConfigCellIdentifierSyntax* parse_config_cell_id();
    syntax::ConfigLiblistSyntax* parse_config_liblist();
    syntax::ConfigRuleClauseSyntax* parse_config_rule_clause();
    syntax::MemberSyntax* parse_extern_member(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);
    syntax::ElabSystemTaskSyntax* parse_elab_system_task(syntax::SyntaxList<syntax::AttributeInstanceSyntax> attributes);

    ParserBase base_;
    ParserOptions options_;
    ParserMetadata meta_;
};

} // namespace slang::parsing
