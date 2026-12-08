//! Base recursive-descent parser infrastructure: token buffering, arbitrary lookahead,
//! expect/consume helpers, error recovery with lossless SkippedTokens trivia, and recursion guard.

use std::collections::VecDeque;

use crate::diagnostics::{DiagCode, Diagnostics};
use crate::parsing::lexer::Lexer;
use crate::parsing::lexer_facts::LexerFacts;
use crate::parsing::preprocessor::Preprocessor;
use crate::parsing::token::{Token, Trivia};
use crate::parsing::token_kind::TokenKind;
use crate::syntax::syntax_facts::SyntaxFacts;
use crate::text::SourceLocation;

pub struct ParserBase<'a> {
    preprocessor: Preprocessor<'a>,
    buffer: VecDeque<Token>,
    last_consumed_loc: SourceLocation,
    consumed_count: u64,
    skipped_trivia: Vec<Token>,
    depth: usize,
    max_depth: usize,
}

impl<'a> ParserBase<'a> {
    pub fn new(preprocessor: Preprocessor<'a>, max_depth: usize) -> Self {
        Self {
            preprocessor,
            buffer: VecDeque::with_capacity(32),
            last_consumed_loc: SourceLocation::NO_LOCATION,
            consumed_count: 0,
            skipped_trivia: Vec::new(),
            depth: 0,
            max_depth,
        }
    }

    #[inline]
    pub const fn consumed_count(&self) -> u64 {
        self.consumed_count
    }

    pub fn preprocessor(&self) -> &Preprocessor<'a> {
        &self.preprocessor
    }

    pub fn preprocessor_mut(&mut self) -> &mut Preprocessor<'a> {
        &mut self.preprocessor
    }

    pub fn diagnostics(&self) -> &Diagnostics {
        self.preprocessor.diagnostics()
    }

    pub fn diagnostics_mut(&mut self) -> &mut Diagnostics {
        self.preprocessor.diagnostics_mut()
    }

    #[inline]
    pub fn enter_recursion(&mut self) -> bool {
        self.depth += 1;
        if self.depth > self.max_depth {
            let loc = self.peek().location();
            self.add_diag(DiagCode::ParseTreeTooDeep, loc);
            return false;
        }
        true
    }

    #[inline]
    pub fn leave_recursion(&mut self) {
        self.depth = self.depth.saturating_sub(1);
    }

    pub fn add_diag(&mut self, code: DiagCode, location: SourceLocation) {
        self.preprocessor.diagnostics_mut().add(code, location);
    }

    pub fn add_diag_arg(&mut self, code: DiagCode, location: SourceLocation, arg: impl Into<crate::diagnostics::DiagArg>) {
        self.preprocessor
            .diagnostics_mut()
            .add(code, location)
            .args
            .push(arg.into());
    }

    #[inline]
    fn ensure_buffered(&mut self, offset: usize) {
        if self.buffer.len() <= offset {
            self.fill_buffer(offset);
        }
    }

    #[cold]
    fn fill_buffer(&mut self, offset: usize) {
        while self.buffer.len() <= offset {
            let tok = self.preprocessor.next();
            self.buffer.push_back(tok);
        }
    }

    /// Peek at the current token (`offset = 0`).
    #[inline]
    pub fn peek(&mut self) -> &Token {
        self.ensure_buffered(0);
        &self.buffer[0]
    }

    /// Peek at the token `offset` positions ahead.
    #[inline]
    pub fn peek_at(&mut self, offset: usize) -> &Token {
        self.ensure_buffered(offset);
        &self.buffer[offset]
    }

    #[inline]
    pub fn peek_kind(&mut self) -> TokenKind {
        self.peek().kind
    }

    #[inline]
    pub fn peek_kind_at(&mut self, offset: usize) -> TokenKind {
        self.peek_at(offset).kind
    }

    #[inline]
    pub fn is_at_end(&mut self) -> bool {
        self.peek_kind() == TokenKind::EndOfFile
    }

    /// Consumes and returns the current token, attaching any accumulated skipped tokens as trivia.
    #[inline]
    pub fn consume(&mut self) -> Token {
        self.ensure_buffered(0);
        let mut tok = self.buffer.pop_front().unwrap();
        if !self.skipped_trivia.is_empty() {
            self.attach_skipped_trivia(&mut tok);
        }
        self.last_consumed_loc = tok.location;
        self.consumed_count += 1;
        tok
    }

    #[cold]
    fn attach_skipped_trivia(&mut self, tok: &mut Token) {
        let skipped = std::mem::take(&mut self.skipped_trivia);
        let mut trivia = Vec::with_capacity(tok.trivia().len() + 1);
        trivia.push(Trivia::new_skipped_tokens(skipped));
        trivia.extend_from_slice(tok.trivia());
        tok.set_trivia(trivia);
    }

    /// Consumes the current token if it matches `kind`, otherwise returns `None`.
    #[inline]
    pub fn consume_if(&mut self, kind: TokenKind) -> Option<Token> {
        if self.peek_kind() == kind {
            Some(self.consume())
        } else {
            None
        }
    }

    /// Consumes the current token if it matches `kind`, otherwise returns an empty `Token`.
    #[inline]
    pub fn consume_if_or_empty(&mut self, kind: TokenKind) -> Token {
        self.consume_if(kind).unwrap_or_else(Token::empty)
    }

    /// Expects the current token to have `kind`. If not, emits a diagnostic and synthesizes a missing token.
    #[inline]
    pub fn expect(&mut self, kind: TokenKind) -> Token {
        if self.peek_kind() == kind {
            return self.consume();
        }
        self.expect_slow(kind)
    }

    #[cold]
    fn expect_slow(&mut self, kind: TokenKind) -> Token {
        let loc = self.peek().location();
        let expected = LexerFacts::get_token_kind_text(kind);
        if !expected.is_empty() {
            self.add_diag_arg(DiagCode::ExpectedToken, loc, expected);
        } else if kind == TokenKind::Identifier {
            self.add_diag(DiagCode::ExpectedIdentifier, loc);
        } else {
            self.add_diag_arg(DiagCode::ExpectedToken, loc, kind.as_str());
        }
        Token::new_missing(kind, loc)
    }

    /// Records a token as skipped trivia (preserving lossless source text).
    pub fn skip_token(&mut self) {
        if self.peek_kind() == TokenKind::EndOfFile {
            return;
        }
        self.ensure_buffered(0);
        let tok = self.buffer.pop_front().unwrap();
        self.skipped_trivia.push(tok);
        self.consumed_count += 1;
    }

    /// Pushes a token back to the front of the lookahead buffer.
    pub fn push_front(&mut self, tok: Token) {
        self.buffer.push_front(tok);
    }

    /// Splits a token at `offset` (e.g., hex literal `1e+2`) and pushes trailing tokens onto the lookahead buffer.
    pub fn split_and_push_trailing(&mut self, tok: &Token, offset: usize) {
        let opts = self.preprocessor.options().lexer_options.clone();
        let kv = self.preprocessor.current_keyword_version();
        let mut trailing = Vec::new();
        Lexer::split_tokens(
            &opts,
            kv,
            tok,
            offset,
            self.preprocessor.diagnostics_mut(),
            &mut trailing,
        );
        for t in trailing.into_iter().rev() {
            self.buffer.push_front(t);
        }
    }

    /// Consumes the final EOF token (attaching any trailing skipped tokens).
    pub fn consume_eof(&mut self) -> Token {
        while self.peek_kind() != TokenKind::EndOfFile {
            self.skip_token();
        }
        self.consume()
    }

    /// Advances past tokens until `predicate` is true or EOF is reached, balancing delimiters.
    pub fn skip_to(&mut self, mut predicate: impl FnMut(TokenKind) -> bool) {
        let mut delim_stack: Vec<TokenKind> = Vec::new();
        while !self.is_at_end() {
            let kind = self.peek_kind();
            if delim_stack.is_empty() && predicate(kind) {
                return;
            }
            if SyntaxFacts::is_open_delim_or_keyword(kind) {
                delim_stack.push(kind);
            } else if let Some(&top) = delim_stack.last() {
                if SyntaxFacts::is_matching_delims(top, kind) {
                    delim_stack.pop();
                }
            }
            self.skip_token();
        }
    }

    pub fn last_consumed_location(&self) -> SourceLocation {
        self.last_consumed_loc
    }
}
