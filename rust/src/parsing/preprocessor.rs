//! SystemVerilog Preprocessor.
//! Ported from upstream vfe::parsing::Preprocessor.

use std::collections::{HashMap, HashSet};

use crate::diagnostics::{DiagCode, Diagnostics};
use crate::numeric::{TimeScale, TimeScaleValue, TimeUnit};
use crate::parsing::lexer::{Lexer, LexerOptions, LexerScratch};
use crate::parsing::lexer_facts::{KeywordVersion, LanguageVersion, LexerFacts};
use crate::parsing::token::{Token, TokenValue, Trivia};
use crate::parsing::token_kind::{TokenKind, TriviaKind};
use crate::syntax::all_syntax::*;
use crate::syntax::syntax_kind::SyntaxKind;
use crate::syntax::syntax_node::{SeparatedSyntaxList, SyntaxElement};
use crate::text::{BufferID, SourceBuffer, SourceLocation, SourceManager, SourceRange};

/// Options controlling preprocessing behavior.
#[derive(Debug, Clone)]
pub struct PreprocessorOptions {
    pub max_include_depth: usize,
    pub predefines: Vec<String>,
    pub undefines: Vec<String>,
    pub language_version: LanguageVersion,
    pub lexer_options: LexerOptions,
}

impl Default for PreprocessorOptions {
    fn default() -> Self {
        Self {
            max_include_depth: 1024,
            predefines: Vec::new(),
            undefines: Vec::new(),
            language_version: LanguageVersion::V1800_2017,
            lexer_options: LexerOptions::default(),
        }
    }
}

#[derive(Debug, Clone)]
pub struct FormalArg {
    pub name: String,
    pub default_tokens: Option<Vec<Token>>,
}

#[derive(Debug, Clone)]
pub struct MacroDefinition {
    pub name: String,
    pub formal_args: Option<Vec<FormalArg>>,
    pub body: Vec<Token>,
    pub location: SourceLocation,
    pub is_intrinsic: bool,
}

#[derive(Debug, Clone)]
struct BranchEntry {
    /// True if any branch in this ifdef/elsif/else chain was taken.
    any_taken: bool,
    /// True if the current branch is active.
    current_active: bool,
    /// True if an `else` has already been seen.
    seen_else: bool,
    location: SourceLocation,
}

#[derive(Debug, Clone)]
struct OwnedLexerState {
    buffer: SourceBuffer,
    pos: usize,
}

#[derive(Debug, Clone)]
struct ExpansionFrame {
    macro_name: String,
    tokens: Vec<Token>,
    index: usize,
}

/// SystemVerilog preprocessor yielding a stream of preprocessed `Token`s with
/// directive trivia preserved losslessly.
pub struct Preprocessor<'a> {
    source_manager: &'a mut SourceManager,
    diagnostics: &'a mut Diagnostics,
    options: PreprocessorOptions,
    macros: HashMap<String, MacroDefinition>,
    active_macros: HashSet<String>,
    lexer_stack: Vec<OwnedLexerState>,
    lexer_scratch: LexerScratch,
    expansion_stack: Vec<ExpansionFrame>,
    branch_stack: Vec<BranchEntry>,
    keyword_version_stack: Vec<KeywordVersion>,
    pending_trivia: Vec<Trivia>,
    scratch_tokens: Vec<Token>,
    // Expansion-stack floors of active `expand_actual_arg` calls.
    actual_arg_floors: Vec<usize>,
    pub default_net_type: TokenKind,
    pub unconnected_drive: TokenKind,
    pub default_time_scale: Option<TimeScale>,
    pub in_cell_define: bool,
}

impl<'a> Preprocessor<'a> {
    pub fn new(
        source_manager: &'a mut SourceManager,
        diagnostics: &'a mut Diagnostics,
        options: PreprocessorOptions,
    ) -> Self {
        let default_kv = LexerFacts::get_default_keyword_version(options.language_version);
        let mut pp = Self {
            source_manager,
            diagnostics,
            options: options.clone(),
            macros: HashMap::new(),
            active_macros: HashSet::new(),
            lexer_stack: Vec::new(),
            lexer_scratch: LexerScratch::new(),
            expansion_stack: Vec::new(),
            branch_stack: Vec::new(),
            keyword_version_stack: vec![default_kv],
            pending_trivia: Vec::new(),
            scratch_tokens: Vec::new(),
            actual_arg_floors: Vec::new(),
            default_net_type: TokenKind::WireKeyword,
            unconnected_drive: TokenKind::Unknown,
            default_time_scale: None,
            in_cell_define: false,
        };

        pp.register_intrinsics();
        pp.apply_predefines(&options.predefines, &options.undefines);
        pp
    }

    fn register_intrinsics(&mut self) {
        for name in ["__FILE__", "__LINE__"] {
            self.macros.insert(
                name.to_string(),
                MacroDefinition {
                    name: name.to_string(),
                    formal_args: None,
                    body: Vec::new(),
                    location: SourceLocation::NO_LOCATION,
                    is_intrinsic: true,
                },
            );
        }
    }

    fn apply_predefines(&mut self, predefines: &[String], undefines: &[String]) {
        const COVERAGE_MACROS: [(&str, &str); 15] = [
            ("SV_COV_START", "0"),
            ("SV_COV_STOP", "1"),
            ("SV_COV_RESET", "2"),
            ("SV_COV_CHECK", "3"),
            ("SV_COV_MODULE", "10"),
            ("SV_COV_HIER", "11"),
            ("SV_COV_ASSERTION", "20"),
            ("SV_COV_FSM_STATE", "21"),
            ("SV_COV_STATEMENT", "22"),
            ("SV_COV_TOGGLE", "23"),
            ("SV_COV_OVERFLOW", "-2"),
            ("SV_COV_ERROR", "-1"),
            ("SV_COV_NOCOV", "0"),
            ("SV_COV_OK", "1"),
            ("SV_COV_PARTIAL", "2"),
        ];
        let define_one = |pp: &mut Self, name: &str, val: &str| {
            let src = format!("`define {name} {val}\n");
            let buf = pp.source_manager.assign_text_with_name("<predefine>", src);
            pp.push_source(buf);
            loop {
                let tok = pp.next();
                if tok.kind == TokenKind::EndOfFile {
                    break;
                }
            }
            pp.pending_trivia.clear();
        };
        for &(name, val) in &COVERAGE_MACROS {
            define_one(self, name, val);
        }
        for def in predefines {
            let (name, val) = match def.split_once('=') {
                Some((k, v)) => (k.trim(), v),
                None => (def.trim(), "1"),
            };
            if name.is_empty() {
                continue;
            }
            define_one(self, name, val);
        }
        for undef in undefines {
            self.macros.remove(undef.trim());
        }
    }

    pub fn push_source(&mut self, buffer: SourceBuffer) {
        let (pos, _) = Lexer::skip_bom(buffer.id, &buffer.data, self.diagnostics);
        self.lexer_stack.push(OwnedLexerState { buffer, pos });
    }

    pub fn current_keyword_version(&self) -> KeywordVersion {
        self.keyword_version_stack
            .last()
            .copied()
            .unwrap_or_else(|| LexerFacts::get_default_keyword_version(self.options.language_version))
    }

    pub fn is_macro_defined(&self, name: &str) -> bool {
        self.macros.contains_key(name)
    }

    pub fn get_defined_macros(&self) -> &HashMap<String, MacroDefinition> {
        &self.macros
    }

    pub fn source_manager(&self) -> &SourceManager {
        self.source_manager
    }

    pub fn source_manager_mut(&mut self) -> &mut SourceManager {
        self.source_manager
    }

    pub fn diagnostics(&self) -> &Diagnostics {
        self.diagnostics
    }

    pub fn diagnostics_mut(&mut self) -> &mut Diagnostics {
        self.diagnostics
    }

    pub fn options(&self) -> &PreprocessorOptions {
        &self.options
    }

    /// Returns the next preprocessed token for the parser.
    pub fn next(&mut self) -> Token {
        let tok = self.next_internal();
        if !self.pending_trivia.is_empty() {
            let mut combined = std::mem::take(&mut self.pending_trivia);
            combined.extend_from_slice(tok.trivia());
            return Token {
                trivia: combined.into(),
                ..tok
            };
        }
        tok
    }

    fn next_internal(&mut self) -> Token {
        loop {
            // 1. Pull from scratch / expansion stack first
            let raw = if let Some(tok) = self.scratch_tokens.pop() {
                tok
            } else if let Some(tok) = self.next_from_expansion() {
                if tok.kind == TokenKind::Directive {
                    if let Some(expanded) = self.handle_directive(tok) {
                        return expanded;
                    }
                    continue;
                }
                return tok;
            } else {
                // 2. Pull raw token from top lexer
                self.next_raw_token()
            };

            match raw.kind {
                TokenKind::EndOfFile => {
                    if self.lexer_stack.len() > 1 {
                        // Finished an included file: preserve any trailing trivia on EOF
                        let popped = self.lexer_stack.pop().unwrap();
                        if !raw.trivia.is_empty() {
                            for t in raw.trivia() {
                                self.pending_trivia.push(t.clone().with_location(raw.location));
                            }
                        }
                        let _ = popped;
                        continue;
                    }
                    // Check for unclosed `ifdef blocks at end of top-level file
                    while let Some(b) = self.branch_stack.pop() {
                        self.diagnostics.add(DiagCode::MissingEndIfDirective, b.location);
                    }
                    return raw;
                }
                TokenKind::Directive => {
                    if let Some(tok) = self.handle_directive(raw) {
                        return tok;
                    }
                }
                TokenKind::LineContinuation => {
                    // Stray line continuation outside macro body
                    self.diagnostics
                        .add(DiagCode::MisplacedDirectiveChar, raw.location);
                    self.pending_trivia.extend_from_slice(raw.trivia());
                    self.pending_trivia
                        .push(Trivia::new_text(TriviaKind::SkippedTokens, raw.raw_text));
                }
                _ => return raw,
            }
        }
    }

    fn next_from_expansion(&mut self) -> Option<Token> {
        while let Some(frame) = self.expansion_stack.last_mut() {
            if frame.index < frame.tokens.len() {
                let tok = frame.tokens[frame.index].clone();
                frame.index += 1;
                return Some(tok);
            }
            let finished = self.expansion_stack.pop().unwrap();
            if !finished.macro_name.is_empty() {
                self.active_macros.remove(&finished.macro_name);
            }
        }
        None
    }

    fn peek_expansion_token(&self) -> Option<&Token> {
        for frame in self.expansion_stack.iter().rev() {
            if frame.index < frame.tokens.len() {
                return Some(&frame.tokens[frame.index]);
            }
        }
        None
    }

    #[inline]
    fn next_raw_token(&mut self) -> Token {
        if let Some(tok) = self.scratch_tokens.pop() {
            return tok;
        }
        if let Some(exp) = self.next_from_expansion() {
            return exp;
        }
        let kv = self.current_keyword_version();
        let Some(state) = self.lexer_stack.last_mut() else {
            return Token::new(TokenKind::EndOfFile, "", SourceLocation::NO_LOCATION, Vec::new());
        };
        let mut lexer = Lexer::new_at(
            state.buffer.id,
            &state.buffer.data,
            state.pos,
            self.diagnostics,
            self.options.lexer_options,
            &mut self.lexer_scratch,
        );
        let tok = lexer.lex_with_keywords(kv);
        state.pos = lexer.pos();
        tok
    }

    fn lex_include_token(&mut self) -> Token {
        let Some(state) = self.lexer_stack.last_mut() else {
            return Token::new(TokenKind::EndOfFile, "", SourceLocation::NO_LOCATION, Vec::new());
        };
        let mut lexer = Lexer::new_at(
            state.buffer.id,
            &state.buffer.data,
            state.pos,
            self.diagnostics,
            self.options.lexer_options,
            &mut self.lexer_scratch,
        );
        let tok = lexer.lex_include_file_name();
        state.pos = lexer.pos();
        tok
    }

    fn is_next_raw_on_same_line(&self, allow_directives: bool, after_continuation: bool) -> bool {
        if let Some(tok) = self.scratch_tokens.last() {
            if !after_continuation && !tok.is_on_same_line() {
                return false;
            }
            if !allow_directives && tok.kind == TokenKind::Directive {
                return tok.directive_kind() == SyntaxKind::MacroUsage;
            }
            return true;
        }
        if let Some(et) = self.peek_expansion_token() {
            if !after_continuation && !et.is_on_same_line() {
                return false;
            }
            if !allow_directives && et.kind == TokenKind::Directive {
                return et.directive_kind() == SyntaxKind::MacroUsage;
            }
            return true;
        }
        let Some(state) = self.lexer_stack.last() else {
            return false;
        };
        Lexer::is_next_token_on_same_line_in(
            &state.buffer.data,
            state.pos,
            self.options.lexer_options.enable_legacy_protect,
            allow_directives,
            after_continuation,
        )
    }

    fn next_raw_on_same_line(&mut self) -> Option<Token> {
        if self.is_next_raw_on_same_line(false, false) {
            Some(self.next_raw_token())
        } else {
            None
        }
    }

    fn skip_disabled_branch(&mut self) -> (String, Token) {
        let mut nesting = 0usize;
        let mut prefix = String::new();

        loop {
            let (tok, from_scratch) = if let Some(st) = self.scratch_tokens.pop() {
                (st, true)
            } else if let Some(exp) = self.next_from_expansion() {
                (exp, false)
            } else {
                break;
            };

            if tok.kind == TokenKind::Directive {
                let dk = tok.directive_kind();
                if dk == SyntaxKind::DefineDirective {
                    while let Some(next_et) = self.peek_expansion_token() {
                        if !next_et.is_on_same_line() {
                            break;
                        }
                        let _ = self.next_from_expansion();
                    }
                    continue;
                }
                if dk == SyntaxKind::IfDefDirective || dk == SyntaxKind::IfNDefDirective {
                    nesting += 1;
                    if from_scratch && !self.source_manager.is_macro_loc(tok.location) {
                        prefix.push_str(&tok.to_full_string());
                    }
                    continue;
                }
                if dk == SyntaxKind::EndIfDirective && nesting > 0 {
                    nesting -= 1;
                    if from_scratch && !self.source_manager.is_macro_loc(tok.location) {
                        prefix.push_str(&tok.to_full_string());
                    }
                    continue;
                }
                if nesting == 0
                    && matches!(
                        dk,
                        SyntaxKind::EndIfDirective
                            | SyntaxKind::ElseDirective
                            | SyntaxKind::ElsIfDirective
                    )
                {
                    return (prefix, tok);
                }
            }
            if from_scratch && !self.source_manager.is_macro_loc(tok.location) {
                prefix.push_str(&tok.to_full_string());
            }
        }

        let (disabled, next_dir) = self.lex_disabled_branch();
        if prefix.is_empty() {
            (disabled, next_dir)
        } else {
            prefix.push_str(&disabled);
            (prefix, next_dir)
        }
    }

    fn lex_disabled_branch(&mut self) -> (String, Token) {
        let Some(state) = self.lexer_stack.last_mut() else {
            return (
                String::new(),
                Token::new(TokenKind::EndOfFile, "", SourceLocation::NO_LOCATION, Vec::new()),
            );
        };
        let mut lexer = Lexer::new_at(
            state.buffer.id,
            &state.buffer.data,
            state.pos,
            self.diagnostics,
            self.options.lexer_options,
            &mut self.lexer_scratch,
        );
        let (disabled, dir_tok) = lexer.lex_disabled_branch();
        state.pos = lexer.pos();
        (disabled, dir_tok)
    }

    fn push_directive_trivia(&mut self, node: SyntaxNode) {
        if self.expansion_stack.is_empty() {
            self.pending_trivia.push(Trivia::new_directive(node));
        }
    }

    fn push_directive_trivia_for(&mut self, node: SyntaxNode, dir_loc: SourceLocation) {
        if self.expansion_stack.is_empty() || !self.source_manager.is_macro_loc(dir_loc) {
            self.pending_trivia.push(Trivia::new_directive(node));
        }
    }

    fn handle_directive(&mut self, directive: Token) -> Option<Token> {
        let kind = directive.directive_kind();
        match kind {
            SyntaxKind::DefineDirective => {
                self.handle_define(directive);
                None
            }
            SyntaxKind::UndefDirective => {
                self.handle_undef(directive);
                None
            }
            SyntaxKind::UndefineAllDirective => {
                self.macros.retain(|_, m| m.is_intrinsic);
                let node = SimpleDirectiveSyntax {
                    kind: SyntaxKind::UndefineAllDirective,
                    directive,
                };
                self.push_directive_trivia(node.into());
                None
            }
            SyntaxKind::IfDefDirective | SyntaxKind::IfNDefDirective => {
                self.handle_ifdef(directive, kind);
                None
            }
            SyntaxKind::ElsIfDirective => {
                self.handle_elsif(directive);
                None
            }
            SyntaxKind::ElseDirective => {
                self.handle_else(directive);
                None
            }
            SyntaxKind::EndIfDirective => {
                self.handle_endif(directive);
                None
            }
            SyntaxKind::IncludeDirective => {
                self.handle_include(directive);
                None
            }
            SyntaxKind::TimeScaleDirective => {
                self.handle_timescale(directive);
                None
            }
            SyntaxKind::DefaultNetTypeDirective => {
                self.handle_default_nettype(directive);
                None
            }
            SyntaxKind::UnconnectedDriveDirective => {
                self.handle_unconnected_drive(directive);
                None
            }
            SyntaxKind::NoUnconnectedDriveDirective => {
                self.unconnected_drive = TokenKind::Unknown;
                let node = SimpleDirectiveSyntax {
                    kind: SyntaxKind::NoUnconnectedDriveDirective,
                    directive,
                };
                self.push_directive_trivia(node.into());
                None
            }
            SyntaxKind::CellDefineDirective => {
                self.in_cell_define = true;
                let node = SimpleDirectiveSyntax {
                    kind: SyntaxKind::CellDefineDirective,
                    directive,
                };
                self.push_directive_trivia(node.into());
                None
            }
            SyntaxKind::EndCellDefineDirective => {
                self.in_cell_define = false;
                let node = SimpleDirectiveSyntax {
                    kind: SyntaxKind::EndCellDefineDirective,
                    directive,
                };
                self.push_directive_trivia(node.into());
                None
            }
            SyntaxKind::ResetAllDirective => {
                self.default_net_type = TokenKind::WireKeyword;
                self.unconnected_drive = TokenKind::Unknown;
                self.default_time_scale = None;
                self.in_cell_define = false;
                let node = SimpleDirectiveSyntax {
                    kind: SyntaxKind::ResetAllDirective,
                    directive,
                };
                self.push_directive_trivia(node.into());
                None
            }
            SyntaxKind::BeginKeywordsDirective => {
                self.handle_begin_keywords(directive);
                None
            }
            SyntaxKind::EndKeywordsDirective => {
                if self.keyword_version_stack.len() > 1 {
                    self.keyword_version_stack.pop();
                } else {
                    self.diagnostics
                        .add(DiagCode::MismatchedEndKeywordsDirective, directive.location);
                }
                let node = SimpleDirectiveSyntax {
                    kind: SyntaxKind::EndKeywordsDirective,
                    directive,
                };
                self.push_directive_trivia(node.into());
                None
            }
            SyntaxKind::LineDirective => {
                self.handle_line_directive(directive);
                None
            }
            SyntaxKind::PragmaDirective => {
                self.handle_pragma(directive);
                None
            }
            SyntaxKind::DefaultDecayTimeDirective => {
                let time = self.next_raw_on_same_line().unwrap_or_else(|| {
                    Token::new_missing(TokenKind::IntegerLiteral, directive.location)
                });
                let node = DefaultDecayTimeDirectiveSyntax { directive, time };
                self.push_directive_trivia(node.into());
                None
            }
            SyntaxKind::DefaultTriregStrengthDirective => {
                let strength = self.next_raw_on_same_line().unwrap_or_else(|| {
                    Token::new_missing(TokenKind::IntegerLiteral, directive.location)
                });
                let node = DefaultTriregStrengthDirectiveSyntax {
                    directive,
                    strength,
                };
                self.push_directive_trivia(node.into());
                None
            }
            SyntaxKind::DelayModeDistributedDirective
            | SyntaxKind::DelayModePathDirective
            | SyntaxKind::DelayModeUnitDirective
            | SyntaxKind::DelayModeZeroDirective
            | SyntaxKind::ProtectDirective
            | SyntaxKind::EndProtectDirective
            | SyntaxKind::ProtectedDirective
            | SyntaxKind::EndProtectedDirective => {
                let node = SimpleDirectiveSyntax { kind, directive };
                self.push_directive_trivia(node.into());
                None
            }
            SyntaxKind::MacroUsage => {
                self.handle_macro_usage(directive);
                None
            }
            _ => {
                self.diagnostics
                    .add(DiagCode::UnknownDirective, directive.location)
                    .args
                    .push(directive.raw_text().to_string().into());
                self.pending_trivia.extend_from_slice(directive.trivia());
                self.pending_trivia
                    .push(Trivia::new_text(TriviaKind::SkippedTokens, directive.raw_text));
                None
            }
        }
    }

    // --- `define / `undef ---

    fn handle_define(&mut self, directive: Token) {
        let name_tok = match self.next_raw_on_same_line() {
            Some(t) if t.kind == TokenKind::Identifier || LexerFacts::is_keyword(t.kind) => t,
            Some(t) => {
                self.diagnostics
                    .add(DiagCode::ExpectedIdentifier, t.location);
                self.scratch_tokens.push(t);
                let node = DefineDirectiveSyntax {
                    directive,
                    name: Token::new_missing(TokenKind::Identifier, SourceLocation::NO_LOCATION),
                    formal_arguments: None,
                    body: Vec::new(),
                };
                self.push_directive_trivia(node.into());
                return;
            }
            None => {
                let dir_loc = directive.location;
                self.diagnostics
                    .add(DiagCode::ExpectedIdentifier, dir_loc);
                let node = DefineDirectiveSyntax {
                    directive,
                    name: Token::new_missing(TokenKind::Identifier, dir_loc),
                    formal_arguments: None,
                    body: Vec::new(),
                };
                self.push_directive_trivia(node.into());
                return;
            }
        };

        let macro_name = name_tok.value_text().to_string();
        let macro_loc = name_tok.location;

        // Check for formal argument list: '(' MUST immediately follow name with NO whitespace!
        let mut formal_args_syntax = None;
        let mut formal_args_def = None;

        if self.is_next_char_open_paren() {
            let open_paren = self.next_raw_token();
            let mut arg_elements = Vec::new();
            let mut formal_defs = Vec::new();
            let close_paren;

            loop {
                let tok = self.next_macro_def_token();
                if tok.kind == TokenKind::CloseParenthesis || tok.kind == TokenKind::EndOfFile {
                    close_paren = tok;
                    break;
                }
                if tok.kind == TokenKind::Comma {
                    arg_elements.push(SyntaxElement::Token(tok));
                    continue;
                }
                let arg_name_str = tok.value_text().to_string();
                let mut default_val = None;
                let mut default_toks = None;

                // Check for '=' default value
                let peek = self.next_macro_def_token();
                let sep_tok;
                if peek.kind == TokenKind::Equals {
                    let equals = peek;
                    let mut dtoks = Vec::new();
                    let mut paren_depth = 0usize;
                    let mut brace_depth = 0usize;
                    let mut bracket_depth = 0usize;
                    loop {
                        let dt = self.next_macro_def_token();
                        if dt.kind == TokenKind::EndOfFile {
                            sep_tok = dt;
                            break;
                        }
                        if paren_depth == 0
                            && brace_depth == 0
                            && bracket_depth == 0
                            && matches!(dt.kind, TokenKind::Comma | TokenKind::CloseParenthesis)
                        {
                            sep_tok = dt;
                            break;
                        }
                        match dt.kind {
                            TokenKind::OpenParenthesis => paren_depth += 1,
                            TokenKind::CloseParenthesis => paren_depth = paren_depth.saturating_sub(1),
                            TokenKind::OpenBrace | TokenKind::ApostropheOpenBrace => brace_depth += 1,
                            TokenKind::CloseBrace => brace_depth = brace_depth.saturating_sub(1),
                            TokenKind::OpenBracket => bracket_depth += 1,
                            TokenKind::CloseBracket => bracket_depth = bracket_depth.saturating_sub(1),
                            _ => {}
                        }
                        dtoks.push(dt);
                    }
                    default_toks = Some(dtoks.clone());
                    default_val = Some(Box::new(MacroArgumentDefaultSyntax {
                        equals,
                        tokens: dtoks,
                    }));
                } else {
                    sep_tok = peek;
                }

                formal_defs.push(FormalArg {
                    name: arg_name_str,
                    default_tokens: default_toks,
                });
                arg_elements.push(SyntaxElement::Node(MacroFormalArgumentSyntax {
                    name: tok,
                    default_value: default_val,
                }));

                if sep_tok.kind == TokenKind::Comma {
                    arg_elements.push(SyntaxElement::Token(sep_tok));
                } else if sep_tok.kind == TokenKind::CloseParenthesis {
                    close_paren = sep_tok;
                    break;
                } else {
                    close_paren = Token::new_missing(TokenKind::CloseParenthesis, sep_tok.location);
                    self.scratch_tokens.push(sep_tok);
                    break;
                }
            }

            formal_args_syntax = Some(Box::new(MacroFormalArgumentListSyntax {
                open_paren,
                args: SeparatedSyntaxList::new(arg_elements),
                close_paren,
            }));
            formal_args_def = Some(formal_defs);
        }

        // Collect macro body tokens until end of line (handling `\` line continuations)
        let mut body = Vec::new();
        let mut body_for_def = Vec::new();
        let mut continuation_active = false;
        let mut pending_eol = false;
        loop {
            if !self.is_next_raw_on_same_line(true, continuation_active) {
                break;
            }
            let tok = self.next_raw_token();
            if tok.kind == TokenKind::EndOfFile {
                self.scratch_tokens.push(tok);
                break;
            }
            if tok.kind == TokenKind::LineContinuation {
                body.push(tok);
                continuation_active = true;
                pending_eol = true;
                continue;
            }
            continuation_active = false;
            let mut def_tok = tok.clone();
            if pending_eol {
                pending_eol = false;
                if def_tok.is_on_same_line() {
                    let mut tr = Vec::with_capacity(def_tok.trivia().len() + 1);
                    tr.push(Trivia::new_static_text(TriviaKind::EndOfLine, "\n"));
                    tr.extend_from_slice(def_tok.trivia());
                    def_tok.set_trivia(tr);
                }
            }
            body_for_def.push(def_tok);
            body.push(tok);
        }

        self.macros.insert(
            macro_name.clone(),
            MacroDefinition {
                name: macro_name,
                formal_args: formal_args_def,
                body: body_for_def,
                location: macro_loc,
                is_intrinsic: false,
            },
        );

        let node = DefineDirectiveSyntax {
            directive,
            name: name_tok,
            formal_arguments: formal_args_syntax,
            body,
        };
        self.push_directive_trivia(node.into());
    }

    fn is_next_char_open_paren(&self) -> bool {
        if let Some(t) = self.scratch_tokens.last() {
            return t.kind == TokenKind::OpenParenthesis && t.trivia.is_empty();
        }
        if let Some(et) = self.peek_expansion_token() {
            return et.kind == TokenKind::OpenParenthesis && et.trivia.is_empty();
        }
        let Some(state) = self.lexer_stack.last() else {
            return false;
        };
        state.buffer.data.as_bytes().get(state.pos) == Some(&b'(')
    }

    fn next_macro_def_token(&mut self) -> Token {
        loop {
            let tok = self.next_raw_token();
            if tok.kind == TokenKind::LineContinuation {
                continue;
            }
            return tok;
        }
    }

    fn handle_undef(&mut self, directive: Token) {
        let name = match self.next_raw_on_same_line() {
            Some(t) => {
                let n = t.value_text().to_string();
                self.macros.remove(&n);
                t
            }
            None => {
                self.diagnostics
                    .add(DiagCode::ExpectedIdentifier, directive.location);
                Token::new_missing(TokenKind::Identifier, directive.location)
            }
        };
        let node = UndefDirectiveSyntax { directive, name };
        self.push_directive_trivia(node.into());
    }

    // --- Conditional compilation (`ifdef, `ifndef, `elsif, `else, `endif) ---

    fn parse_conditional_expr(&mut self) -> (SyntaxNode, bool) {
        self.parse_cond_or()
    }

    fn parse_cond_or(&mut self) -> (SyntaxNode, bool) {
        let (mut left, mut val) = self.parse_cond_and();
        while self.is_next_raw_on_same_line(false, false) {
            let tok = self.next_raw_token();
            if matches!(
                tok.kind,
                TokenKind::DoubleOr | TokenKind::MinusArrow | TokenKind::LessThanMinusArrow
            ) {
                let op_kind = tok.kind;
                let (right, rval) = self.parse_cond_and();
                val = match op_kind {
                    TokenKind::DoubleOr => val || rval,
                    TokenKind::MinusArrow => !val || rval,
                    TokenKind::LessThanMinusArrow => val == rval,
                    _ => val,
                };
                left = BinaryConditionalDirectiveExpressionSyntax {
                    left: Box::new(left),
                    op: tok,
                    right: Box::new(right),
                }
                .into();
            } else {
                self.scratch_tokens.push(tok);
                break;
            }
        }
        (left, val)
    }

    fn parse_cond_and(&mut self) -> (SyntaxNode, bool) {
        let (mut left, mut val) = self.parse_cond_primary();
        while self.is_next_raw_on_same_line(false, false) {
            let tok = self.next_raw_token();
            if tok.kind == TokenKind::DoubleAnd {
                let (right, rval) = self.parse_cond_primary();
                val = val && rval;
                left = BinaryConditionalDirectiveExpressionSyntax {
                    left: Box::new(left),
                    op: tok,
                    right: Box::new(right),
                }
                .into();
            } else {
                self.scratch_tokens.push(tok);
                break;
            }
        }
        (left, val)
    }

    fn parse_cond_primary(&mut self) -> (SyntaxNode, bool) {
        let Some(tok) = self.next_raw_on_same_line() else {
            let missing = Token::new_missing(TokenKind::Identifier, SourceLocation::NO_LOCATION);
            return (NamedConditionalDirectiveExpressionSyntax { name: missing }.into(), false);
        };
        match tok.kind {
            TokenKind::Exclamation => {
                let (operand, val) = self.parse_cond_primary();
                (
                    UnaryConditionalDirectiveExpressionSyntax {
                        op: tok,
                        operand: Box::new(operand),
                    }
                    .into(),
                    !val,
                )
            }
            TokenKind::OpenParenthesis => {
                let (operand, val) = self.parse_conditional_expr();
                let close = match self.next_raw_on_same_line() {
                    Some(t) if t.kind == TokenKind::CloseParenthesis => t,
                    Some(t) => {
                        self.scratch_tokens.push(t);
                        Token::new_missing(TokenKind::CloseParenthesis, tok.location)
                    }
                    None => Token::new_missing(TokenKind::CloseParenthesis, tok.location),
                };
                (
                    ParenthesizedConditionalDirectiveExpressionSyntax {
                        open_paren: tok,
                        operand: Box::new(operand),
                        close_paren: close,
                    }
                    .into(),
                    val,
                )
            }
            _ => {
                let defined = self.macros.contains_key(tok.value_text());
                (
                    NamedConditionalDirectiveExpressionSyntax { name: tok }.into(),
                    defined,
                )
            }
        }
    }

    fn handle_ifdef(&mut self, directive: Token, kind: SyntaxKind) {
        let loc = directive.location;
        let (expr, cond_val) = self.parse_conditional_expr();
        let take = if kind == SyntaxKind::IfNDefDirective {
            !cond_val
        } else {
            cond_val
        };

        self.branch_stack.push(BranchEntry {
            any_taken: take,
            current_active: take,
            seen_else: false,
            location: loc,
        });

        let mut disabled_tokens = Vec::new();
        if !take {
            let (disabled_text, next_dir) = self.skip_disabled_branch();
            let from_macro = !self.expansion_stack.is_empty() && self.source_manager.is_macro_loc(loc);
            if !disabled_text.is_empty() {
                if from_macro {
                    self.pending_trivia.push(Trivia::new_text(TriviaKind::DisabledText, disabled_text));
                } else {
                    disabled_tokens.push(Token::new(
                        TokenKind::Unknown,
                        "",
                        SourceLocation::NO_LOCATION,
                        vec![Trivia::new_text(TriviaKind::DisabledText, disabled_text)],
                    ));
                }
            }
            let node = ConditionalBranchDirectiveSyntax {
                kind,
                directive,
                expr: Box::new(expr),
                disabled_tokens,
            };
            self.push_directive_trivia_for(node.into(), loc);
            if next_dir.kind == TokenKind::Directive {
                self.handle_directive(next_dir);
            } else {
                self.scratch_tokens.push(next_dir);
            }
        } else {
            let node = ConditionalBranchDirectiveSyntax {
                kind,
                directive,
                expr: Box::new(expr),
                disabled_tokens,
            };
            self.push_directive_trivia_for(node.into(), loc);
        }
    }

    fn handle_elsif(&mut self, directive: Token) {
        let loc = directive.location;
        let (expr, cond_val) = self.parse_conditional_expr();
        let take = if let Some(entry) = self.branch_stack.last_mut() {
            if entry.seen_else {
                self.diagnostics
                    .add(DiagCode::UnexpectedConditionalDirective, loc);
                false
            } else if entry.any_taken {
                entry.current_active = false;
                false
            } else if cond_val {
                entry.any_taken = true;
                entry.current_active = true;
                true
            } else {
                entry.current_active = false;
                false
            }
        } else {
            self.diagnostics
                .add(DiagCode::UnexpectedConditionalDirective, loc);
            false
        };

        let mut disabled_tokens = Vec::new();
        if !take {
            let (disabled_text, next_dir) = self.skip_disabled_branch();
            let from_macro = !self.expansion_stack.is_empty() && self.source_manager.is_macro_loc(loc);
            if !disabled_text.is_empty() {
                if from_macro {
                    self.pending_trivia.push(Trivia::new_text(TriviaKind::DisabledText, disabled_text));
                } else {
                    disabled_tokens.push(Token::new(
                        TokenKind::Unknown,
                        "",
                        SourceLocation::NO_LOCATION,
                        vec![Trivia::new_text(TriviaKind::DisabledText, disabled_text)],
                    ));
                }
            }
            let node = ConditionalBranchDirectiveSyntax {
                kind: SyntaxKind::ElsIfDirective,
                directive,
                expr: Box::new(expr),
                disabled_tokens,
            };
            self.push_directive_trivia_for(node.into(), loc);
            if next_dir.kind == TokenKind::Directive {
                self.handle_directive(next_dir);
            } else {
                self.scratch_tokens.push(next_dir);
            }
        } else {
            let node = ConditionalBranchDirectiveSyntax {
                kind: SyntaxKind::ElsIfDirective,
                directive,
                expr: Box::new(expr),
                disabled_tokens,
            };
            self.push_directive_trivia_for(node.into(), loc);
        }
    }

    fn handle_else(&mut self, directive: Token) {
        let loc = directive.location;
        let take = if let Some(entry) = self.branch_stack.last_mut() {
            if entry.seen_else {
                self.diagnostics
                    .add(DiagCode::UnexpectedConditionalDirective, loc);
                false
            } else {
                entry.seen_else = true;
                let t = !entry.any_taken;
                entry.any_taken = true;
                entry.current_active = t;
                t
            }
        } else {
            self.diagnostics
                .add(DiagCode::UnexpectedConditionalDirective, loc);
            false
        };

        let mut disabled_tokens = Vec::new();
        if !take {
            let (disabled_text, next_dir) = self.skip_disabled_branch();
            let from_macro = !self.expansion_stack.is_empty() && self.source_manager.is_macro_loc(loc);
            if !disabled_text.is_empty() {
                if from_macro {
                    self.pending_trivia.push(Trivia::new_text(TriviaKind::DisabledText, disabled_text));
                } else {
                    disabled_tokens.push(Token::new(
                        TokenKind::Unknown,
                        "",
                        SourceLocation::NO_LOCATION,
                        vec![Trivia::new_text(TriviaKind::DisabledText, disabled_text)],
                    ));
                }
            }
            let node = UnconditionalBranchDirectiveSyntax {
                kind: SyntaxKind::ElseDirective,
                directive,
                disabled_tokens,
            };
            self.push_directive_trivia_for(node.into(), loc);
            if next_dir.kind == TokenKind::Directive {
                self.handle_directive(next_dir);
            } else {
                self.scratch_tokens.push(next_dir);
            }
        } else {
            let node = UnconditionalBranchDirectiveSyntax {
                kind: SyntaxKind::ElseDirective,
                directive,
                disabled_tokens,
            };
            self.push_directive_trivia(node.into());
        }
    }

    fn handle_endif(&mut self, directive: Token) {
        if self.branch_stack.pop().is_none() {
            self.diagnostics
                .add(DiagCode::UnexpectedConditionalDirective, directive.location);
        }
        let node = UnconditionalBranchDirectiveSyntax {
            kind: SyntaxKind::EndIfDirective,
            directive,
            disabled_tokens: Vec::new(),
        };
        self.push_directive_trivia(node.into());
    }

    // --- `include ---

    fn handle_include(&mut self, directive: Token) {
        let dir_loc = directive.location;
        let mut file_tok = if let Some(exp) = self.next_from_expansion() {
            if exp.kind == TokenKind::LessThan {
                let loc = exp.location;
                let mut angle_buf = String::from("<");
                while let Some(t) = self.next_from_expansion() {
                    angle_buf.push_str(&t.raw_text);
                    if t.kind == TokenKind::GreaterThan {
                        break;
                    }
                }
                Token::new(TokenKind::IncludeFileName, angle_buf, loc, Vec::new())
            } else {
                exp
            }
        } else if !self.lexer_stack.is_empty() {
            self.lex_include_token()
        } else {
            Token::new_missing(TokenKind::IncludeFileName, dir_loc)
        };

        // Allow macro expansion for the include filename (e.g., `` `include `MY_HEADER ``)
        if file_tok.kind == TokenKind::Directive && file_tok.directive_kind() == SyntaxKind::MacroUsage {
            self.handle_macro_usage(file_tok);
            if let Some(expanded) = self.next_from_expansion() {
                file_tok = expanded;
            } else {
                file_tok = Token::new_missing(TokenKind::IncludeFileName, dir_loc);
            }
        }

        let is_system = file_tok.raw_text.starts_with('<');
        let path_str = match &file_tok.value {
            TokenValue::Text(s) => s.clone(),
            _ => {
                let raw = file_tok.raw_text.as_str();
                if raw.len() >= 2 && (raw.starts_with('"') || raw.starts_with('<')) {
                    raw[1..raw.len() - 1].to_string()
                } else {
                    raw.to_string()
                }
            }
        };

        let node = IncludeDirectiveSyntax {
            directive,
            file_name: file_tok,
        };
        self.push_directive_trivia(node.into());

        if self.lexer_stack.len() >= self.options.max_include_depth {
            self.diagnostics.add(DiagCode::ExceededMaxIncludeDepth, dir_loc);
            return;
        }

        if !path_str.is_empty() {
            let search_loc = self
                .lexer_stack
                .last()
                .map(|s| SourceLocation::new(s.buffer.id, 0))
                .unwrap_or(dir_loc);
            let res = self
                .source_manager
                .read_header(&path_str, search_loc, is_system)
                .or_else(|_| self.source_manager.read_header(&path_str, dir_loc, is_system));
            match res {
                Ok(buf) => {
                    self.push_source(buf);
                }
                Err(_) => {
                    self.diagnostics
                        .add(DiagCode::CouldNotOpenIncludeFile, dir_loc)
                        .args
                        .push(path_str.into());
                }
            }
        }
    }

    // --- Other directives ---

    fn handle_timescale(&mut self, directive: Token) {
        let loc = directive.location;
        let unit_tok = self.parse_timescale_token(loc);
        let slash_tok = match self.next_raw_on_same_line() {
            Some(t) if t.kind == TokenKind::Slash => t,
            Some(t) => {
                self.scratch_tokens.push(t);
                Token::new_missing(TokenKind::Slash, loc)
            }
            None => Token::new_missing(TokenKind::Slash, loc),
        };
        let prec_tok = self.parse_timescale_token(loc);

        if let (Some(u), Some(p)) = (parse_ts_value(&unit_tok), parse_ts_value(&prec_tok)) {
            self.default_time_scale = Some(TimeScale {
                base: u,
                precision: p,
            });
        }

        let node = TimeScaleDirectiveSyntax {
            directive,
            time_unit: unit_tok,
            slash: slash_tok,
            time_precision: prec_tok,
        };
        self.push_directive_trivia(node.into());
    }

    fn parse_timescale_token(&mut self, fallback_loc: SourceLocation) -> Token {
        let Some(tok) = self.next_raw_on_same_line() else {
            return Token::new_missing(TokenKind::TimeLiteral, fallback_loc);
        };
        if tok.kind == TokenKind::TimeLiteral {
            return tok;
        }
        // Handle separated `1 ns` (integer followed by unit identifier)
        if tok.kind == TokenKind::IntegerLiteral {
            if let Some(next) = self.next_raw_on_same_line() {
                if let Some(unit) = TimeUnit::from_suffix(next.raw_text()) {
                    let combined_raw = format!("{}{}", tok.raw_text, next.to_full_string());
                    let val = tok.int_value().and_then(|v| v.as_u64()).unwrap_or(1) as f64;
                    return Token::new(TokenKind::TimeLiteral, combined_raw, tok.location, tok.trivia)
                        .with_value(TokenValue::Time(val, unit));
                } else {
                    self.scratch_tokens.push(next);
                }
            }
        }
        tok
    }

    fn handle_default_nettype(&mut self, directive: Token) {
        let net_type = match self.next_raw_on_same_line() {
            Some(t) => {
                if t.raw_text == "none" {
                    self.default_net_type = TokenKind::Unknown;
                } else if crate::syntax::SyntaxFacts::is_net_type(t.kind) {
                    self.default_net_type = t.kind;
                } else {
                    self.diagnostics.add(DiagCode::ExpectedNetType, t.location);
                }
                t
            }
            None => {
                self.diagnostics
                    .add(DiagCode::ExpectedNetType, directive.location);
                Token::new_missing(TokenKind::WireKeyword, directive.location)
            }
        };
        let node = DefaultNetTypeDirectiveSyntax {
            directive,
            net_type,
        };
        self.push_directive_trivia(node.into());
    }

    fn handle_unconnected_drive(&mut self, directive: Token) {
        let strength = match self.next_raw_on_same_line() {
            Some(t) => {
                if matches!(t.kind, TokenKind::Pull0Keyword | TokenKind::Pull1Keyword) {
                    self.unconnected_drive = t.kind;
                }
                t
            }
            None => Token::new_missing(TokenKind::Pull0Keyword, directive.location),
        };
        let node = UnconnectedDriveDirectiveSyntax {
            directive,
            strength,
        };
        self.push_directive_trivia(node.into());
    }

    fn handle_begin_keywords(&mut self, directive: Token) {
        let ver_tok = match self.next_raw_on_same_line() {
            Some(t) => {
                if t.kind == TokenKind::StringLiteral {
                    if let Some(kv) = LexerFacts::get_keyword_version(t.value_text()) {
                        self.keyword_version_stack.push(kv);
                    } else {
                        self.diagnostics
                            .add(DiagCode::UnrecognizedKeywordVersion, t.location);
                    }
                }
                t
            }
            None => Token::new_missing(TokenKind::StringLiteral, directive.location),
        };
        let node = BeginKeywordsDirectiveSyntax {
            directive,
            version_specifier: ver_tok,
        };
        self.push_directive_trivia(node.into());
    }

    fn handle_line_directive(&mut self, directive: Token) {
        let loc = directive.location;
        let line_number = self
            .next_raw_on_same_line()
            .unwrap_or_else(|| Token::new_missing(TokenKind::IntegerLiteral, loc));
        let file_name = self
            .next_raw_on_same_line()
            .unwrap_or_else(|| Token::new_missing(TokenKind::StringLiteral, loc));
        let level = self
            .next_raw_on_same_line()
            .unwrap_or_else(|| Token::new_missing(TokenKind::IntegerLiteral, loc));

        if let (Some(ln), TokenKind::StringLiteral) = (
            line_number.int_value().and_then(|v| v.as_u64()),
            file_name.kind,
        ) {
            let lvl = level
                .int_value()
                .and_then(|v| v.as_u64())
                .unwrap_or(0) as u8;
            self.source_manager.add_line_directive(
                loc,
                ln as usize,
                file_name.value_text().to_string(),
                lvl,
            );
        }

        let node = LineDirectiveSyntax {
            directive,
            line_number,
            file_name,
            level,
        };
        self.push_directive_trivia(node.into());
    }

    fn handle_pragma(&mut self, directive: Token) {
        let loc = directive.location;
        let name = self
            .next_raw_on_same_line()
            .unwrap_or_else(|| Token::new_missing(TokenKind::Identifier, loc));
        let mut args = SeparatedSyntaxList::empty();
        while let Some(tok) = self.next_raw_on_same_line() {
            if tok.kind == TokenKind::Comma {
                args.push_token(tok);
            } else {
                let expr = self.parse_pragma_expr(tok);
                args.push_node(expr);
            }
        }
        let node = PragmaDirectiveSyntax {
            directive,
            name,
            args,
        };
        self.push_directive_trivia(node.into());
    }

    fn parse_pragma_expr(&mut self, first: Token) -> SyntaxNode {
        if first.kind == TokenKind::OpenParenthesis {
            let mut values = SeparatedSyntaxList::empty();
            let close_paren;
            loop {
                let Some(tok) = self.next_raw_on_same_line() else {
                    close_paren = Token::new_missing(TokenKind::CloseParenthesis, first.location);
                    break;
                };
                if tok.kind == TokenKind::CloseParenthesis {
                    close_paren = tok;
                    break;
                }
                if tok.kind == TokenKind::Comma {
                    values.push_token(tok);
                } else {
                    let inner = self.parse_pragma_expr(tok);
                    values.push_node(inner);
                }
            }
            return ParenPragmaExpressionSyntax {
                open_paren: first,
                values,
                close_paren,
            }
            .into();
        }
        if let Some(next) = self.next_raw_on_same_line() {
            if next.kind == TokenKind::Equals {
                let val_tok = self
                    .next_raw_on_same_line()
                    .unwrap_or_else(|| Token::new_missing(TokenKind::Identifier, next.location));
                let val = self.parse_pragma_expr(val_tok);
                return NameValuePragmaExpressionSyntax {
                    name: first,
                    equals: next,
                    value: Box::new(val),
                }
                .into();
            } else {
                self.scratch_tokens.push(next);
            }
        }
        SimplePragmaExpressionSyntax { value: first }.into()
    }

    // --- Macro expansion ---

    fn handle_macro_usage(&mut self, directive: Token) {
        let loc = directive.location;
        let raw_name = directive.raw_text.trim_start_matches('`');
        let name = raw_name.strip_prefix('\\').unwrap_or(raw_name).to_string();

        let Some(def) = self.macros.get(&name).cloned() else {
            self.diagnostics
                .add(DiagCode::UnknownDirective, loc)
                .args
                .push(name.into());
            let node = MacroUsageSyntax {
                directive,
                args: None,
            };
            self.push_directive_trivia(node.into());
            return;
        };

        // Handle intrinsic macros `__FILE__` and `__LINE__`
        if def.is_intrinsic {
            let usage_node = MacroUsageSyntax {
                directive,
                args: None,
            };
            self.push_directive_trivia(usage_node.into());

            let exp_buf = self.source_manager.create_expansion_source(
                loc,
                SourceRange::new(loc, loc.add(name.len() + 1)),
                &name,
                false,
            );
            let exp_loc = SourceLocation::new(exp_buf, 0);
            let tok = if name == "__FILE__" {
                let fname = self.source_manager.get_file_name(loc).to_string();
                let raw = format!("\"{fname}\"");
                Token::new(TokenKind::StringLiteral, raw, exp_loc, Vec::new())
                    .with_value(TokenValue::Text(fname))
            } else {
                let line = self.source_manager.get_line_number(loc);
                let raw = line.to_string();
                let sv_int = crate::numeric::SVInt::from_u64(32, line as u64, true);
                Token::new(TokenKind::IntegerLiteral, raw, exp_loc, Vec::new())
                    .with_value(TokenValue::Int(sv_int))
            };
            self.expansion_stack.push(ExpansionFrame {
                macro_name: name,
                tokens: vec![tok],
                index: 0,
            });
            return;
        }

        // Prevent infinite recursion
        if self.active_macros.contains(&name) {
            self.diagnostics
                .add(DiagCode::RecursiveMacro, loc)
                .args
                .push(name.into());
            let node = MacroUsageSyntax {
                directive,
                args: None,
            };
            self.push_directive_trivia(node.into());
            return;
        }

        // Parse actual arguments if function-like macro
        let mut actual_args_syntax = None;
        let mut actual_arg_values: Vec<Vec<Token>> = Vec::new();
        let mut end_loc = loc.add(directive.raw_text.len());

        if let Some(ref formals) = def.formal_args {
            let first_tok = self.next_token_for_macro_call();
            if first_tok.kind != TokenKind::OpenParenthesis {
                self.diagnostics
                    .add(DiagCode::ExpectedMacroArgs, first_tok.location);
                if self.actual_arg_floors.is_empty() || first_tok.kind != TokenKind::EndOfFile {
                    self.scratch_tokens.push(first_tok);
                }
                let node = MacroUsageSyntax {
                    directive,
                    args: None,
                };
                self.push_directive_trivia(node.into());
                return;
            }
            let open_paren = first_tok;
            let mut arg_elements = Vec::new();
            let mut current_tokens = Vec::new();
            let mut paren_depth = 0usize;
            let mut brace_depth = 0usize;
            let mut bracket_depth = 0usize;
            let close_paren;

            loop {
                let tok = self.next_token_for_macro_call();
                if tok.kind == TokenKind::EndOfFile {
                    self.diagnostics
                        .add(DiagCode::UnbalancedMacroArgDims, tok.location)
                        .args
                    .push(")".into());
                    close_paren = Token::new_missing(TokenKind::CloseParenthesis, tok.location);
                    if self.actual_arg_floors.is_empty() {
                        self.scratch_tokens.push(tok);
                    }
                    break;
                }
                if paren_depth == 0 && brace_depth == 0 && bracket_depth == 0 {
                    if tok.kind == TokenKind::CloseParenthesis {
                        if !current_tokens.is_empty() || !arg_elements.is_empty() {
                            actual_arg_values.push(current_tokens.clone());
                            arg_elements.push(SyntaxElement::Node(MacroActualArgumentSyntax {
                                tokens: std::mem::take(&mut current_tokens),
                            }));
                        }
                        end_loc = tok.range().end();
                        close_paren = tok;
                        break;
                    }
                    if tok.kind == TokenKind::Comma {
                        actual_arg_values.push(current_tokens.clone());
                        arg_elements.push(SyntaxElement::Node(MacroActualArgumentSyntax {
                            tokens: std::mem::take(&mut current_tokens),
                        }));
                        arg_elements.push(SyntaxElement::Token(tok));
                        continue;
                    }
                }
                match tok.kind {
                    TokenKind::OpenParenthesis => paren_depth += 1,
                    TokenKind::CloseParenthesis => paren_depth = paren_depth.saturating_sub(1),
                    TokenKind::OpenBrace | TokenKind::ApostropheOpenBrace => brace_depth += 1,
                    TokenKind::CloseBrace => brace_depth = brace_depth.saturating_sub(1),
                    TokenKind::OpenBracket => bracket_depth += 1,
                    TokenKind::CloseBracket => bracket_depth = bracket_depth.saturating_sub(1),
                    _ => {}
                }
                current_tokens.push(tok);
            }

            actual_args_syntax = Some(Box::new(MacroActualArgumentListSyntax {
                open_paren,
                args: SeparatedSyntaxList::new(arg_elements),
                close_paren,
            }));

            // Check arg count against formals (supporting defaults)
            if actual_arg_values.len() > formals.len() {
                self.diagnostics.add(DiagCode::TooManyActualMacroArgs, loc);
            }
        }

        let usage_node = MacroUsageSyntax {
            directive,
            args: actual_args_syntax,
        };
        self.push_directive_trivia(usage_node.into());

        if def.formal_args.is_some() {
            for av in &mut actual_arg_values {
                let has_macro_call = av.iter().any(|t| {
                    t.kind == TokenKind::Directive && t.directive_kind() == SyntaxKind::MacroUsage
                });
                if has_macro_call {
                    let toks = std::mem::take(av);
                    *av = self.expand_actual_arg(toks);
                }
            }
        }

        // Perform parameter substitution, stringification, and token pasting
        let arg_map: HashMap<&str, Vec<Token>> = if let Some(ref formals) = def.formal_args {
            let mut map = HashMap::new();
            for (i, f) in formals.iter().enumerate() {
                let supplied = actual_arg_values.get(i).cloned().unwrap_or_default();
                let resolved = if supplied.is_empty() {
                    f.default_tokens.clone().unwrap_or_default()
                } else {
                    supplied
                };
                map.insert(f.name.as_str(), resolved);
            }
            map
        } else {
            HashMap::new()
        };

        let exp_buf = self.source_manager.create_expansion_source(
            def.location,
            SourceRange::new(loc, end_loc),
            &name,
            false,
        );

        let expanded = self.expand_macro_body(&def.body, &arg_map, exp_buf);
        if !expanded.is_empty() {
            self.active_macros.insert(name.clone());
            self.expansion_stack.push(ExpansionFrame {
                macro_name: name,
                tokens: expanded,
                index: 0,
            });
        }
    }

    fn expand_actual_arg(&mut self, arg_toks: Vec<Token>) -> Vec<Token> {
        let saved_depth = self.expansion_stack.len();
        self.actual_arg_floors.push(saved_depth);
        let result = self.expand_actual_arg_inner(arg_toks, saved_depth);
        self.actual_arg_floors.pop();
        result
    }

    fn expand_actual_arg_inner(&mut self, arg_toks: Vec<Token>, saved_depth: usize) -> Vec<Token> {
        self.expansion_stack.push(ExpansionFrame {
            macro_name: String::new(),
            tokens: arg_toks,
            index: 0,
        });
        let mut result = Vec::new();
        while self.expansion_stack.len() > saved_depth {
            let (done, tok_opt) = {
                let frame = self.expansion_stack.last_mut().unwrap();
                if frame.index >= frame.tokens.len() {
                    (true, None)
                } else {
                    let t = frame.tokens[frame.index].clone();
                    frame.index += 1;
                    (false, Some(t))
                }
            };
            if done {
                let finished = self.expansion_stack.pop().unwrap();
                if !finished.macro_name.is_empty() {
                    self.active_macros.remove(&finished.macro_name);
                }
                continue;
            }
            let tok = tok_opt.unwrap();
            if tok.kind == TokenKind::Directive && tok.directive_kind() == SyntaxKind::MacroUsage {
                let raw_name = tok.raw_text.trim_start_matches('`');
                let mname = raw_name.strip_prefix('\\').unwrap_or(raw_name);
                if self.is_macro_defined(mname) {
                    self.handle_macro_usage(tok);
                    continue;
                }
            }
            result.push(tok);
        }
        result
    }

    fn next_token_for_macro_call(&mut self) -> Token {
        if let Some(tok) = self.scratch_tokens.pop() {
            return tok;
        }
        if let Some(&floor) = self.actual_arg_floors.last() {
            loop {
                let len = self.expansion_stack.len();
                if len < floor + 1 {
                    break;
                }
                let frame = self.expansion_stack.last_mut().unwrap();
                if frame.index < frame.tokens.len() {
                    let tok = frame.tokens[frame.index].clone();
                    frame.index += 1;
                    return tok;
                }
                if len == floor + 1 {
                    break;
                }
                let finished = self.expansion_stack.pop().unwrap();
                if !finished.macro_name.is_empty() {
                    self.active_macros.remove(&finished.macro_name);
                }
            }
            return Token::new(TokenKind::EndOfFile, "", SourceLocation::NO_LOCATION, Vec::new());
        }
        if let Some(tok) = self.next_from_expansion() {
            return tok;
        }
        self.next_raw_token()
    }

    fn expand_macro_body(
        &mut self,
        body: &[Token],
        arg_map: &HashMap<&str, Vec<Token>>,
        exp_buf: BufferID,
    ) -> Vec<Token> {
        let kv = self.current_keyword_version();
        let mut substituted: Vec<Token> = Vec::new();
        let mut i = 0;

        // Pass 1: Substitute arguments and handle stringification (`" ... `")
        while i < body.len() {
            let tok = &body[i];
            if matches!(tok.kind, TokenKind::MacroQuote | TokenKind::MacroTripleQuote) {
                let start_tok = tok.clone();
                let close_kind = tok.kind;
                i += 1;
                let mut str_body = Vec::new();
                let mut end_tok = None;
                while i < body.len() {
                    if body[i].kind == close_kind {
                        end_tok = Some(body[i].clone());
                        i += 1;
                        break;
                    }
                    let cur = &body[i];
                    if cur.kind == TokenKind::MacroPaste {
                        i += 1;
                        continue;
                    }
                    if let Some(replacement) = arg_map.get(cur.value_text()) {
                        for (j, rt) in replacement.iter().enumerate() {
                            let mut c = rt.clone();
                            if j == 0 {
                                c.trivia = cur.trivia.clone();
                            }
                            str_body.push(c);
                        }
                    } else {
                        str_body.push(cur.clone());
                    }
                    i += 1;
                }
                let str_tok = Lexer::stringify(
                    &self.options.lexer_options,
                    &start_tok,
                    &str_body,
                    end_tok.as_ref(),
                );
                substituted.push(str_tok);
                continue;
            }

            if tok.kind == TokenKind::Directive && tok.directive_kind() == SyntaxKind::MacroUsage {
                let dname = tok.raw_text.trim_start_matches('`');
                if let Some(replacement) = arg_map.get(dname) {
                    if !replacement.is_empty() {
                        let combined = format!("`{}", replacement[0].raw_text());
                        let dkind = LexerFacts::get_directive_kind(
                            &combined[1..],
                            self.options.lexer_options.enable_legacy_protect,
                        );
                        substituted.push(
                            Token::new(
                                TokenKind::Directive,
                                combined,
                                tok.location,
                                tok.trivia.clone(),
                            )
                            .with_value(TokenValue::Directive(dkind)),
                        );
                        for rt in &replacement[1..] {
                            substituted.push(rt.clone());
                        }
                        i += 1;
                        continue;
                    }
                }
            }

            if (tok.kind == TokenKind::Identifier || LexerFacts::is_keyword(tok.kind))
                && arg_map.contains_key(tok.value_text())
            {
                let replacement = &arg_map[tok.value_text()];
                if replacement.is_empty() {
                    // Preserve empty argument marker for token pasting
                    substituted.push(Token::new(
                        TokenKind::EmptyMacroArgument,
                        "",
                        tok.location,
                        tok.trivia.clone(),
                    ));
                } else {
                    for (j, rt) in replacement.iter().enumerate() {
                        let mut c = rt.clone();
                        if j == 0 {
                            c.trivia = tok.trivia.clone();
                        } else if c.trivia().iter().any(|t| t.kind == TriviaKind::EndOfLine) {
                            let new_triv: Vec<Trivia> = c
                                .trivia()
                                .iter()
                                .map(|t| {
                                    if t.kind == TriviaKind::EndOfLine {
                                        Trivia::new_static_text(TriviaKind::Whitespace, " ")
                                    } else {
                                        t.clone()
                                    }
                                })
                                .collect();
                            c.set_trivia(new_triv);
                        }
                        substituted.push(c);
                    }
                }
            } else {
                substituted.push(tok.clone());
            }
            i += 1;
        }

        // Pass 2: Handle token pasting (``)
        let mut pasted: Vec<Token> = Vec::new();
        let mut k = 0;
        while k < substituted.len() {
            if substituted[k].kind == TokenKind::MacroPaste {
                k += 1;
                // Skip past empty macro arguments on the right
                while k < substituted.len() && substituted[k].kind == TokenKind::EmptyMacroArgument {
                    k += 1;
                }
                if k < substituted.len() {
                    let mut right = substituted[k].clone();
                    k += 1;
                    let is_ident_char = |b: u8| b.is_ascii_alphanumeric() || b == b'_' || b == b'$';
                    let mut combined_right: Option<String> = None;
                    while k < substituted.len() {
                        let next_t = &substituted[k];
                        if !next_t.trivia().is_empty()
                            || matches!(
                                next_t.kind,
                                TokenKind::MacroPaste
                                    | TokenKind::EmptyMacroArgument
                                    | TokenKind::EndOfFile
                            )
                        {
                            break;
                        }
                        let cur_bytes = combined_right
                            .as_deref()
                            .unwrap_or(&right.raw_text)
                            .as_bytes();
                        let nxt_bytes = next_t.raw_text.as_bytes();
                        if cur_bytes.last().copied().is_some_and(is_ident_char)
                            && nxt_bytes.first().copied().is_some_and(is_ident_char)
                        {
                            let buf = combined_right
                                .get_or_insert_with(|| right.raw_text.to_string());
                            buf.push_str(&next_t.raw_text);
                            k += 1;
                        } else {
                            break;
                        }
                    }
                    if let Some(buf) = combined_right {
                        right = Token::new(
                            TokenKind::Identifier,
                            buf,
                            right.location,
                            right.trivia.clone(),
                        );
                    }
                    // Find non-empty left token
                    while pasted
                        .last()
                        .is_some_and(|t| t.kind == TokenKind::EmptyMacroArgument)
                    {
                        pasted.pop();
                    }
                    if let Some(left) = pasted.pop() {
                        if left.kind == TokenKind::Slash && right.kind == TokenKind::Star {
                            let mut text = String::from("/*");
                            while k < substituted.len() {
                                let cur = &substituted[k];
                                k += 1;
                                if cur.kind == TokenKind::Star {
                                    let mut next = k;
                                    while next < substituted.len()
                                        && matches!(
                                            substituted[next].kind,
                                            TokenKind::MacroPaste | TokenKind::EmptyMacroArgument
                                        )
                                    {
                                        next += 1;
                                    }
                                    if next < substituted.len()
                                        && substituted[next].kind == TokenKind::Slash
                                    {
                                        text.push_str("*/");
                                        k = next + 1;
                                        break;
                                    }
                                }
                                if !matches!(
                                    cur.kind,
                                    TokenKind::MacroPaste | TokenKind::EmptyMacroArgument
                                ) {
                                    for tr in cur.trivia() {
                                        text.push_str(tr.raw_text());
                                    }
                                    text.push_str(&cur.raw_text);
                                }
                            }
                            let mut triv = left.trivia().to_vec();
                            triv.push(Trivia::new_text(TriviaKind::BlockComment, text));
                            pasted.push(Token::new(
                                TokenKind::EmptyMacroArgument,
                                "",
                                left.location,
                                triv,
                            ));
                            continue;
                        }
                        if left.kind == TokenKind::Slash && right.kind == TokenKind::Slash {
                            let mut text = String::from("//");
                            while k < substituted.len() {
                                if substituted[k]
                                    .trivia()
                                    .iter()
                                    .any(|t| t.kind == TriviaKind::EndOfLine)
                                {
                                    break;
                                }
                                let cur = &substituted[k];
                                k += 1;
                                if !matches!(
                                    cur.kind,
                                    TokenKind::MacroPaste | TokenKind::EmptyMacroArgument
                                ) {
                                    for tr in cur.trivia() {
                                        text.push_str(tr.raw_text());
                                    }
                                    text.push_str(&cur.raw_text);
                                }
                            }
                            let mut triv = left.trivia().to_vec();
                            triv.push(Trivia::new_text(TriviaKind::LineComment, text));
                            pasted.push(Token::new(
                                TokenKind::EmptyMacroArgument,
                                "",
                                left.location,
                                triv,
                            ));
                            continue;
                        }
                        let mut joined = Vec::new();
                        if Lexer::concatenate_tokens(
                            &self.options.lexer_options,
                            kv,
                            &left,
                            &right,
                            &mut joined,
                        ) {
                            pasted.extend(joined);
                        } else {
                            pasted.push(left);
                            pasted.push(right);
                        }
                    } else {
                        pasted.push(right);
                    }
                }
                continue;
            }
            pasted.push(substituted[k].clone());
            k += 1;
        }

        // Pass 3: Strip EmptyMacroArgument placeholders and relocate tokens into expansion buffer
        let mut out = Vec::with_capacity(pasted.len());
        let mut offset = 0usize;
        let mut carry_trivia: Vec<Trivia> = Vec::new();
        for mut tok in pasted {
            if tok.kind == TokenKind::EmptyMacroArgument {
                carry_trivia.extend_from_slice(tok.trivia());
                continue;
            }
            if !carry_trivia.is_empty() {
                let mut merged = std::mem::take(&mut carry_trivia);
                merged.extend_from_slice(tok.trivia());
                tok.set_trivia(merged);
            }
            if out.is_empty() && !tok.trivia.is_empty() {
                let filtered: Vec<Trivia> = tok
                    .trivia()
                    .iter()
                    .filter(|t| t.kind != TriviaKind::Whitespace)
                    .cloned()
                    .collect();
                tok.set_trivia(filtered);
            }
            tok.location = SourceLocation::new(exp_buf, offset);
            offset += tok.raw_text.len().max(1);
            out.push(tok);
        }
        out
    }
}

fn parse_ts_value(tok: &Token) -> Option<TimeScaleValue> {
    if let TokenValue::Time(val, unit) = tok.value {
        TimeScaleValue::from_literal(val, unit)
    } else {
        None
    }
}
