//! SystemVerilog source lexer.
//! Ported from upstream slang::parsing::Lexer.

use std::collections::HashSet;
use std::hash::{BuildHasherDefault, Hasher};
use std::sync::Arc;

use crate::diagnostics::{DiagCode, Diagnostics};
use crate::numeric::{Logic, TimeUnit};
use crate::parsing::lexer_facts::{KeywordVersion, LanguageVersion, LexerFacts};
use crate::parsing::number_parser::NumberParser;
use crate::parsing::token::{
    LiteralBase, NumericTokenFlags, Token, TokenStr, TokenValue, Trivia, TriviaList,
};
use crate::parsing::token_kind::{KnownSystemName, TokenKind, TriviaKind};
use crate::syntax::syntax_kind::SyntaxKind;
use crate::text::char_info::*;
use crate::text::{BufferID, SourceBuffer, SourceLocation, SourceManager};

/// Fast non-cryptographic FNV-1a hasher for identifier interning (zero deps).
#[derive(Default)]
pub(crate) struct FnvHasher(u64);

impl Hasher for FnvHasher {
    #[inline]
    fn finish(&self) -> u64 {
        self.0
    }

    #[inline]
    fn write(&mut self, bytes: &[u8]) {
        let mut h = if self.0 == 0 { 0xcbf29ce484222325 } else { self.0 };
        for &b in bytes {
            h ^= b as u64;
            h = h.wrapping_mul(0x100000001b3);
        }
        self.0 = h;
    }
}

/// Reusable per-preprocessor scratch buffers shared across `Lexer::new_at` calls
/// to avoid per-token heap allocations and intern identifiers across the whole compilation unit.
pub struct LexerScratch {
    pub(crate) trivia_buf: Vec<Trivia>,
    pub(crate) ident_intern: HashSet<Arc<str>, BuildHasherDefault<FnvHasher>>,
}

impl Default for LexerScratch {
    fn default() -> Self {
        Self::new()
    }
}

impl LexerScratch {
    pub fn new() -> Self {
        Self {
            trivia_buf: Vec::with_capacity(8),
            ident_intern: HashSet::with_capacity_and_hasher(256, BuildHasherDefault::default()),
        }
    }
}

enum ScratchRef<'a> {
    Owned(LexerScratch),
    Borrowed(&'a mut LexerScratch),
}

impl<'a> ScratchRef<'a> {
    #[inline]
    fn get_mut(&mut self) -> &mut LexerScratch {
        match self {
            ScratchRef::Owned(s) => s,
            ScratchRef::Borrowed(s) => s,
        }
    }
}

/// Options controlling lexing behavior.
#[derive(Debug, Clone, Copy)]
pub struct LexerOptions {
    pub max_errors: u32,
    pub language_version: LanguageVersion,
    pub enable_legacy_protect: bool,
    pub allow_macro_trailing_space: bool,
}

impl Default for LexerOptions {
    fn default() -> Self {
        Self {
            max_errors: 16,
            language_version: LanguageVersion::V1800_2017,
            enable_legacy_protect: false,
            allow_macro_trailing_space: false,
        }
    }
}

/// SystemVerilog lexer producing lossless `Token`s with attached leading `Trivia`.
pub struct Lexer<'a> {
    buffer_id: BufferID,
    source: &'a str,
    bytes: &'a [u8],
    pos: usize,
    mark_pos: usize,
    scratch: ScratchRef<'a>,
    error_count: u32,
    file_path_mode: bool,
    pub options: LexerOptions,
    diagnostics: &'a mut Diagnostics,
}

impl<'a> Lexer<'a> {
    /// Checks and skips a UTF-8 or UTF-16 BOM at offset 0 of `source`, reporting a diagnostic
    /// for UTF-16 BOMs. Returns the starting byte offset.
    pub(crate) fn skip_bom(
        buffer_id: BufferID,
        source: &str,
        diagnostics: &mut Diagnostics,
    ) -> (usize, u32) {
        let bytes = source.as_bytes();
        if bytes.len() >= 2
            && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF))
        {
            diagnostics.add(DiagCode::UnicodeBOM, SourceLocation::new(buffer_id, 0));
            return (2, 1);
        }
        if bytes.len() >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF {
            return (3, 0);
        }
        (0, 0)
    }

    pub fn new(
        buffer_id: BufferID,
        source: &'a str,
        diagnostics: &'a mut Diagnostics,
        options: LexerOptions,
    ) -> Self {
        let bytes = source.as_bytes();
        let (pos, error_count) = Self::skip_bom(buffer_id, source, diagnostics);
        Self {
            buffer_id,
            source,
            bytes,
            pos,
            mark_pos: pos,
            scratch: ScratchRef::Owned(LexerScratch {
                trivia_buf: Vec::new(),
                ident_intern: HashSet::with_hasher(BuildHasherDefault::default()),
            }),
            error_count,
            file_path_mode: false,
            options,
            diagnostics,
        }
    }

    /// Zero-allocation constructor reusing caller-owned scratch buffers and starting at `pos`.
    #[inline]
    pub(crate) fn new_at(
        buffer_id: BufferID,
        source: &'a str,
        pos: usize,
        diagnostics: &'a mut Diagnostics,
        options: LexerOptions,
        scratch: &'a mut LexerScratch,
    ) -> Self {
        Self {
            buffer_id,
            source,
            bytes: source.as_bytes(),
            pos,
            mark_pos: pos,
            scratch: ScratchRef::Borrowed(scratch),
            error_count: 0,
            file_path_mode: false,
            options,
            diagnostics,
        }
    }

    #[inline]
    pub fn pos(&self) -> usize {
        self.pos
    }

    pub fn from_buffer<'b>(
        buffer: &'b SourceBuffer,
        diagnostics: &'b mut Diagnostics,
        options: LexerOptions,
    ) -> Lexer<'b> {
        Lexer::new(buffer.id, &buffer.data, diagnostics, options)
    }

    pub fn buffer_id(&self) -> BufferID {
        self.buffer_id
    }

    pub fn set_file_path_mode(&mut self, enable: bool) {
        self.file_path_mode = enable;
    }

    pub fn lex(&mut self) -> Token {
        let kv = LexerFacts::get_default_keyword_version(self.options.language_version);
        self.lex_with_keywords(kv)
    }

    pub fn lex_with_keywords(&mut self, keyword_version: KeywordVersion) -> Token {
        self.scratch.get_mut().trivia_buf.clear();
        self.lex_trivia(false);

        self.mark();
        let token = self.lex_token(keyword_version);

        if token.kind != TokenKind::EndOfFile && self.error_count > self.options.max_errors {
            self.add_diag(DiagCode::TooManyLexerErrors, self.pos);
            let rest = &self.source[self.pos..];
            let mut trivia = token.trivia().to_vec();
            if !rest.is_empty() {
                trivia.push(Trivia::new_text(TriviaKind::DisabledText, rest));
            }
            self.pos = self.bytes.len();
            return Token::new(TokenKind::Unknown, token.raw_text, token.location, trivia);
        }

        token
    }

    /// Lexes an include file name (`"..."` or `<...>`) on the current line.
    pub fn lex_include_file_name(&mut self) -> Token {
        self.scratch.get_mut().trivia_buf.clear();
        self.lex_trivia(true);
        self.mark();

        let c = self.peek(0);
        if c == b'"' || c == b'<' {
            let close = if c == b'"' { b'"' } else { b'>' };
            self.advance(1);
            let mut val = String::new();
            while self.pos < self.bytes.len() {
                let ch = self.peek(0);
                if ch == close {
                    self.advance(1);
                    return self.create_with_value(TokenKind::IncludeFileName, TokenValue::Text(val));
                }
                if is_newline(ch) {
                    self.add_diag(DiagCode::ExpectedClosingQuote, self.pos);
                    return self.create_with_value(TokenKind::IncludeFileName, TokenValue::Text(val));
                }
                val.push(ch as char);
                self.advance(1);
            }
            self.add_diag(DiagCode::ExpectedClosingQuote, self.pos);
            return self.create_with_value(TokenKind::IncludeFileName, TokenValue::Text(val));
        }

        let kv = LexerFacts::get_default_keyword_version(self.options.language_version);
        self.lex_token(kv)
    }

    /// Stateless check whether the next non-whitespace/non-comment token starting at `pos`
    /// in `source` is on the same line.
    pub fn is_next_token_on_same_line_in(
        source: &str,
        mut p: usize,
        enable_legacy_protect: bool,
        allow_directives: bool,
        after_continuation: bool,
    ) -> bool {
        let bytes = source.as_bytes();
        if after_continuation {
            while p < bytes.len() && is_horizontal_whitespace(bytes[p]) {
                p += 1;
            }
            if p < bytes.len() && bytes[p] == b'\r' {
                p += 1;
            }
            if p < bytes.len() && bytes[p] == b'\n' {
                p += 1;
            }
        }
        while p < bytes.len() {
            match bytes[p] {
                b'\r' | b'\n' => return false,
                b' ' | b'\t' | 0x0b | 0x0c => p += 1,
                b'/' if p + 1 < bytes.len() && bytes[p + 1] == b'/' => {
                    p += 2;
                    while p < bytes.len() && !is_newline(bytes[p]) {
                        p += 1;
                    }
                    if allow_directives && p > 0 && bytes[p - 1] == b'\\' {
                        if p < bytes.len() && bytes[p] == b'\r' {
                            p += 1;
                        }
                        if p < bytes.len() && bytes[p] == b'\n' {
                            p += 1;
                        }
                    }
                }
                b'/' if p + 1 < bytes.len() && bytes[p + 1] == b'*' => {
                    p += 2;
                    while p + 1 < bytes.len() && !(bytes[p] == b'*' && bytes[p + 1] == b'/') {
                        p += 1;
                    }
                    if p + 1 < bytes.len() {
                        p += 2;
                    } else {
                        p = bytes.len();
                    }
                }
                b'`' => {
                    if allow_directives {
                        return true;
                    }
                    // Only macro usages count as on the same line; built-in directives do not.
                    let start = p + 1;
                    let mut end = start;
                    if end < bytes.len() && bytes[end] == b'\\' {
                        return true;
                    }
                    while end < bytes.len() && is_identifier_char(bytes[end]) {
                        end += 1;
                    }
                    let name = &source[start..end];
                    return LexerFacts::get_directive_kind(name, enable_legacy_protect)
                        == SyntaxKind::MacroUsage;
                }
                _ => return true,
            }
        }
        false
    }

    /// Checks whether the next non-whitespace/non-comment token is on the same line.
    pub fn is_next_token_on_same_line(
        &self,
        allow_directives: bool,
        after_continuation: bool,
    ) -> bool {
        Self::is_next_token_on_same_line_in(
            self.source,
            self.pos,
            self.options.enable_legacy_protect,
            allow_directives,
            after_continuation,
        )
    }

    /// Skips disabled text inside an inactive `` `ifdef ``/`` `ifndef ``/`` `else `` branch
    /// until the next conditional directive (`ifdef, `ifndef, `elsif, `else, `endif) or EOF.
    /// Returns the raw disabled text and the directive token (or EOF).
    pub fn lex_disabled_branch(&mut self) -> (String, Token) {
        let start = self.pos;
        let mut nesting = 0usize;

        while self.pos < self.bytes.len() {
            let b = self.bytes[self.pos];
            match b {
                b'/' if self.peek(1) == b'/' => {
                    self.pos += 2;
                    while self.pos < self.bytes.len() && !is_newline(self.bytes[self.pos]) {
                        self.pos += 1;
                    }
                }
                b'/' if self.peek(1) == b'*' => {
                    self.pos += 2;
                    while self.pos + 1 < self.bytes.len()
                        && !(self.bytes[self.pos] == b'*' && self.bytes[self.pos + 1] == b'/')
                    {
                        self.pos += 1;
                    }
                    if self.pos + 1 < self.bytes.len() {
                        self.pos += 2;
                    } else {
                        self.pos = self.bytes.len();
                    }
                }
                b'"' => {
                    // Skip string literal so directives inside strings don't terminate disabled branch
                    self.pos += 1;
                    while self.pos < self.bytes.len() {
                        let sc = self.bytes[self.pos];
                        if sc == b'\\' && self.pos + 1 < self.bytes.len() {
                            self.pos += 2;
                        } else if sc == b'"' || is_newline(sc) {
                            if sc == b'"' {
                                self.pos += 1;
                            }
                            break;
                        } else {
                            self.pos += 1;
                        }
                    }
                }
                b'`' => {
                    let dir_pos = self.pos;
                    let mut end = dir_pos + 1;
                    while end < self.bytes.len() && is_identifier_char(self.bytes[end]) {
                        end += 1;
                    }
                    let name = &self.source[dir_pos + 1..end];
                    let kind = LexerFacts::get_directive_kind(name, self.options.enable_legacy_protect);
                    match kind {
                        SyntaxKind::DefineDirective => {
                            // Directives inside a `define body do not terminate a skipped `ifdef block (IEEE 1800 §22.5.1)
                            self.pos = end;
                            let len = self.bytes.len();
                            while self.pos < len {
                                let dc = self.bytes[self.pos];
                                if dc == b'/' && self.pos + 1 < len && self.bytes[self.pos + 1] == b'/' {
                                    self.pos += 2;
                                    while self.pos < len && !is_newline(self.bytes[self.pos]) {
                                        self.pos += 1;
                                    }
                                    if self.pos > 0 && self.bytes[self.pos - 1] == b'\\' {
                                        if self.pos < len && self.bytes[self.pos] == b'\r' {
                                            self.pos += 1;
                                        }
                                        if self.pos < len && self.bytes[self.pos] == b'\n' {
                                            self.pos += 1;
                                        }
                                        continue;
                                    }
                                    break;
                                }
                                if dc == b'/' && self.pos + 1 < len && self.bytes[self.pos + 1] == b'*' {
                                    self.pos += 2;
                                    while self.pos + 1 < len
                                        && !(self.bytes[self.pos] == b'*' && self.bytes[self.pos + 1] == b'/')
                                    {
                                        self.pos += 1;
                                    }
                                    self.pos = if self.pos + 1 < len { self.pos + 2 } else { len };
                                    continue;
                                }
                                if dc == b'\\' {
                                    if self.pos + 1 < len && self.bytes[self.pos + 1] == b'\n' {
                                        self.pos += 2;
                                        continue;
                                    }
                                    if self.pos + 2 < len
                                        && self.bytes[self.pos + 1] == b'\r'
                                        && self.bytes[self.pos + 2] == b'\n'
                                    {
                                        self.pos += 3;
                                        continue;
                                    }
                                    if self.pos + 1 < len && self.bytes[self.pos + 1] == b'\r' {
                                        self.pos += 2;
                                        continue;
                                    }
                                }
                                if is_newline(dc) {
                                    self.pos += 1;
                                    break;
                                }
                                self.pos += 1;
                            }
                        }
                        SyntaxKind::IfDefDirective | SyntaxKind::IfNDefDirective => {
                            nesting += 1;
                            self.pos = end;
                        }
                        SyntaxKind::EndIfDirective => {
                            if nesting == 0 {
                                let disabled = self.source[start..dir_pos].to_string();
                                self.pos = dir_pos;
                                self.scratch.get_mut().trivia_buf.clear();
                                self.mark();
                                self.pos = end;
                                let tok = self.create_with_value(
                                    TokenKind::Directive,
                                    TokenValue::Directive(kind),
                                );
                                return (disabled, tok);
                            } else {
                                nesting -= 1;
                                self.pos = end;
                            }
                        }
                        SyntaxKind::ElseDirective | SyntaxKind::ElsIfDirective => {
                            if nesting == 0 {
                                let disabled = self.source[start..dir_pos].to_string();
                                self.pos = dir_pos;
                                self.scratch.get_mut().trivia_buf.clear();
                                self.mark();
                                self.pos = end;
                                let tok = self.create_with_value(
                                    TokenKind::Directive,
                                    TokenValue::Directive(kind),
                                );
                                return (disabled, tok);
                            } else {
                                self.pos = end;
                            }
                        }
                        _ => {
                            self.pos = end.max(dir_pos + 1);
                        }
                    }
                }
                _ => {
                    self.pos += 1;
                }
            }
        }

        let disabled = self.source[start..self.pos].to_string();
        let eof = Token::new(
            TokenKind::EndOfFile,
            "",
            SourceLocation::new(self.buffer_id, self.pos),
            Vec::new(),
        );
        (disabled, eof)
    }

    /// Concatenates two tokens together (for `` `` `` macro token pasting).
    pub fn concatenate_tokens(
        options: &LexerOptions,
        keyword_version: KeywordVersion,
        left: &Token,
        right: &Token,
        results: &mut Vec<Token>,
    ) -> bool {
        let left_text = left.raw_text();
        let right_text = right.raw_text();
        if left_text.is_empty() || right_text.is_empty() {
            return false;
        }
        let combined = format!("{left_text}{right_text}");
        let mut diags = Diagnostics::new();
        let mut lexer = Lexer::new(BufferID::PLACEHOLDER, &combined, &mut diags, options.clone());
        let first = lexer.lex_with_keywords(keyword_version);
        if first.kind == TokenKind::Unknown
            || first.raw_text().is_empty()
            || lexer.diagnostics.has_errors()
        {
            return false;
        }

        let mut loc = left.location();
        let first_len = first.raw_text().len();
        results.push(
            first
                .with_trivia(left.trivia().to_vec())
                .with_location(loc),
        );
        loc = loc.add(first_len);

        loop {
            let tok = lexer.lex_with_keywords(keyword_version);
            if tok.kind == TokenKind::EndOfFile {
                break;
            }
            let len = tok.raw_text().len();
            results.push(tok.with_location(loc));
            loc = loc.add(len);
        }

        true
    }

    /// Stringifies a slice of macro tokens (for `` `" ... `" ``).
    pub fn stringify(
        options: &LexerOptions,
        start_token: &Token,
        body_tokens: &[Token],
        end_token: Option<&Token>,
    ) -> Token {
        let mut text = String::new();
        let triple = start_token.kind == TokenKind::MacroTripleQuote;
        text.push_str(if triple { "\"\"\"" } else { "\"" });

        let push_trivia = |tok: &Token, out: &mut String| {
            for t in tok.trivia() {
                if t.kind == TriviaKind::Whitespace || (triple && t.kind == TriviaKind::EndOfLine) {
                    out.push_str(t.raw_text());
                }
            }
        };

        for cur in body_tokens {
            push_trivia(cur, &mut text);
            if cur.kind == TokenKind::MacroEscapedQuote {
                text.push_str("\\\"");
            } else if cur.kind == TokenKind::StringLiteral {
                let raw = cur.raw_text();
                if raw.starts_with("\"\"\"") && raw.len() >= 6 {
                    text.push_str("\\\"\\\"\\\"");
                    text.push_str(&raw[3..raw.len() - 3]);
                    text.push_str("\\\"\\\"\\\"");
                } else if raw.len() >= 2 {
                    text.push_str("\\\"");
                    text.push_str(&raw[1..raw.len() - 1]);
                    text.push_str("\\\"");
                }
            } else if cur.kind != TokenKind::EmptyMacroArgument {
                text.push_str(cur.raw_text());
            }
        }
        if let Some(et) = end_token {
            push_trivia(et, &mut text);
        }
        text.push_str(if triple { "\"\"\"" } else { "\"" });

        let mut unused = Diagnostics::new();
        let mut lexer = Lexer::new(BufferID::PLACEHOLDER, &text, &mut unused, options.clone());
        let tok = lexer.lex();
        tok.with_trivia(start_token.trivia().to_vec())
            .with_location(start_token.location())
    }

    /// Splits a token at `offset` and re-lexes the remainder.
    pub fn split_tokens(
        options: &LexerOptions,
        keyword_version: KeywordVersion,
        source_token: &Token,
        offset: usize,
        diagnostics: &mut Diagnostics,
        results: &mut Vec<Token>,
    ) {
        let raw = &source_token.raw_text()[offset..];
        if raw.is_empty() {
            return;
        }
        let mut lexer = Lexer::new(BufferID::PLACEHOLDER, raw, diagnostics, options.clone());
        let mut loc = source_token.location().add(offset);
        loop {
            let tok = lexer.lex_with_keywords(keyword_version);
            if tok.kind == TokenKind::EndOfFile {
                break;
            }
            let len = tok.raw_text().len();
            results.push(tok.with_location(loc));
            loc = loc.add(len);
        }
    }

    // --- Internal scanning helpers ---

    #[inline]
    fn peek(&self, offset: usize) -> u8 {
        self.bytes.get(self.pos + offset).copied().unwrap_or(0)
    }

    #[inline]
    fn at_end(&self) -> bool {
        self.pos >= self.bytes.len()
    }

    #[inline]
    fn advance(&mut self, n: usize) {
        self.pos = (self.pos + n).min(self.bytes.len());
    }

    #[inline]
    fn consume(&mut self, expected: u8) -> bool {
        if self.pos < self.bytes.len() && self.bytes[self.pos] == expected {
            self.pos += 1;
            true
        } else {
            false
        }
    }

    #[inline]
    fn mark(&mut self) {
        self.mark_pos = self.pos;
    }

    #[inline]
    fn lexeme(&self) -> &str {
        &self.source[self.mark_pos..self.pos]
    }

    fn add_diag(&mut self, code: DiagCode, offset: usize) {
        self.diagnostics
            .add(code, SourceLocation::new(self.buffer_id, offset));
    }

    #[inline]
    fn intern_str(&mut self, s: &str) -> TokenStr {
        if s.is_empty() {
            return TokenStr::Static("");
        }
        if s.len() <= 48 {
            let intern = &mut self.scratch.get_mut().ident_intern;
            if let Some(existing) = intern.get(s) {
                return TokenStr::Shared(Arc::clone(existing));
            }
            let arc: Arc<str> = Arc::from(s);
            if intern.len() < 8192 {
                intern.insert(Arc::clone(&arc));
            }
            return TokenStr::Shared(arc);
        }
        TokenStr::Shared(Arc::from(s))
    }

    #[inline]
    fn create(&mut self, kind: TokenKind) -> Token {
        let fixed = LexerFacts::get_token_kind_text(kind);
        let text = if !fixed.is_empty() {
            TokenStr::Static(fixed)
        } else {
            let s = &self.source[self.mark_pos..self.pos];
            self.intern_str(s)
        };
        let loc = SourceLocation::new(self.buffer_id, self.mark_pos);
        let trivia = TriviaList::from_scratch_vec(&mut self.scratch.get_mut().trivia_buf);
        Token::new(kind, text, loc, trivia)
    }

    #[inline]
    fn create_with_value(&mut self, kind: TokenKind, value: TokenValue) -> Token {
        self.create(kind).with_value(value)
    }

    fn lex_trivia(&mut self, stop_after_newline: bool) {
        let bytes = self.bytes;
        let len = bytes.len();
        let mut pos = self.pos;

        while pos < len {
            let start = pos;
            match bytes[pos] {
                b' ' | b'\t' | 0x0b | 0x0c => {
                    pos += 1;
                    while pos < len && matches!(bytes[pos], b' ' | b'\t' | 0x0b | 0x0c) {
                        pos += 1;
                    }
                    self.scratch
                        .get_mut()
                        .trivia_buf
                        .push(Trivia::from_whitespace(&self.source[start..pos]));
                }
                b'\n' => {
                    pos += 1;
                    self.scratch
                        .get_mut()
                        .trivia_buf
                        .push(Trivia::new_static_text(TriviaKind::EndOfLine, "\n"));
                    if stop_after_newline {
                        self.pos = pos;
                        return;
                    }
                }
                b'\r' => {
                    pos += 1;
                    let text = if pos < len && bytes[pos] == b'\n' {
                        pos += 1;
                        "\r\n"
                    } else {
                        "\r"
                    };
                    self.scratch
                        .get_mut()
                        .trivia_buf
                        .push(Trivia::new_static_text(TriviaKind::EndOfLine, text));
                    if stop_after_newline {
                        self.pos = pos;
                        return;
                    }
                }
                b'/' if !self.file_path_mode && pos + 1 < len => {
                    let next = bytes[pos + 1];
                    if next == b'/' {
                        pos += 2;
                        while pos < len && bytes[pos] != b'\n' && bytes[pos] != b'\r' {
                            pos += 1;
                        }
                        self.scratch.get_mut().trivia_buf.push(Trivia::new_text(
                            TriviaKind::LineComment,
                            &self.source[start..pos],
                        ));
                    } else if next == b'*' {
                        pos += 2;
                        let mut terminated = false;
                        while pos + 1 < len {
                            if bytes[pos] == b'*' && bytes[pos + 1] == b'/' {
                                pos += 2;
                                terminated = true;
                                break;
                            }
                            pos += 1;
                        }
                        if !terminated {
                            pos = len;
                            self.pos = pos;
                            self.add_diag(DiagCode::UnterminatedBlockComment, start);
                        }
                        self.scratch.get_mut().trivia_buf.push(Trivia::new_text(
                            TriviaKind::BlockComment,
                            &self.source[start..pos],
                        ));
                    } else {
                        self.pos = pos;
                        return;
                    }
                }
                _ => {
                    self.pos = pos;
                    return;
                }
            }
        }
        self.pos = pos;
    }

    fn lex_token(&mut self, keyword_version: KeywordVersion) -> Token {
        if self.at_end() {
            return self.create(TokenKind::EndOfFile);
        }

        let c = self.peek(0);
        self.advance(1);

        match c {
            0 => {
                self.error_count += 1;
                self.add_diag(DiagCode::EmbeddedNull, self.mark_pos);
                self.create(TokenKind::Unknown)
            }
            b'!' => {
                if self.consume(b'=') {
                    match self.peek(0) {
                        b'=' => {
                            self.advance(1);
                            self.create(TokenKind::ExclamationDoubleEquals)
                        }
                        b'?' => {
                            self.advance(1);
                            self.create(TokenKind::ExclamationEqualsQuestion)
                        }
                        _ => self.create(TokenKind::ExclamationEquals),
                    }
                } else {
                    self.create(TokenKind::Exclamation)
                }
            }
            b'"' => self.lex_string_literal(),
            b'#' => match self.peek(0) {
                b'#' => {
                    self.advance(1);
                    self.create(TokenKind::DoubleHash)
                }
                b'-' if self.peek(1) == b'#' => {
                    self.advance(2);
                    self.create(TokenKind::HashMinusHash)
                }
                b'=' if self.peek(1) == b'#' => {
                    self.advance(2);
                    self.create(TokenKind::HashEqualsHash)
                }
                _ => self.create(TokenKind::Hash),
            },
            b'$' => self.lex_dollar_sign(),
            b'%' => {
                if self.consume(b'=') {
                    self.create(TokenKind::PercentEqual)
                } else {
                    self.create(TokenKind::Percent)
                }
            }
            b'&' => match self.peek(0) {
                b'&' => {
                    self.advance(1);
                    if self.consume(b'&') {
                        self.create(TokenKind::TripleAnd)
                    } else {
                        self.create(TokenKind::DoubleAnd)
                    }
                }
                b'=' => {
                    self.advance(1);
                    self.create(TokenKind::AndEqual)
                }
                _ => self.create(TokenKind::And),
            },
            b'\'' => {
                if self.consume(b'{') {
                    self.create(TokenKind::ApostropheOpenBrace)
                } else {
                    self.lex_apostrophe()
                }
            }
            b'(' => self.create(TokenKind::OpenParenthesis),
            b')' => self.create(TokenKind::CloseParenthesis),
            b'*' => match self.peek(0) {
                b'*' => {
                    self.advance(1);
                    self.create(TokenKind::DoubleStar)
                }
                b'=' => {
                    self.advance(1);
                    self.create(TokenKind::StarEqual)
                }
                b'>' => {
                    self.advance(1);
                    self.create(TokenKind::StarArrow)
                }
                _ => self.create(TokenKind::Star),
            },
            b'+' => match self.peek(0) {
                b'+' => {
                    self.advance(1);
                    self.create(TokenKind::DoublePlus)
                }
                b'=' if self.peek(1) != b'>' => {
                    self.advance(1);
                    self.create(TokenKind::PlusEqual)
                }
                b':' => {
                    self.advance(1);
                    self.create(TokenKind::PlusColon)
                }
                b'/' if self.peek(1) == b'-' => {
                    self.advance(2);
                    self.create(TokenKind::PlusDivMinus)
                }
                b'%' if self.peek(1) == b'-' => {
                    self.advance(2);
                    self.create(TokenKind::PlusModMinus)
                }
                _ => self.create(TokenKind::Plus),
            },
            b',' => self.create(TokenKind::Comma),
            b'-' => match self.peek(0) {
                b'-' => {
                    self.advance(1);
                    self.create(TokenKind::DoubleMinus)
                }
                b'=' if self.peek(1) != b'>' => {
                    self.advance(1);
                    self.create(TokenKind::MinusEqual)
                }
                b':' => {
                    self.advance(1);
                    self.create(TokenKind::MinusColon)
                }
                b'>' => {
                    self.advance(1);
                    if self.consume(b'>') {
                        self.create(TokenKind::MinusDoubleArrow)
                    } else {
                        self.create(TokenKind::MinusArrow)
                    }
                }
                _ => self.create(TokenKind::Minus),
            },
            b'.' => self.create(TokenKind::Dot),
            b'/' => {
                if self.consume(b'=') {
                    self.create(TokenKind::SlashEqual)
                } else {
                    self.create(TokenKind::Slash)
                }
            }
            b'0'..=b'9' => {
                self.pos -= 1;
                self.lex_numeric_literal()
            }
            b':' => match self.peek(0) {
                b'=' => {
                    self.advance(1);
                    self.create(TokenKind::ColonEquals)
                }
                b'/' => {
                    let after = self.peek(1);
                    if after == b'/' || after == b'*' {
                        self.create(TokenKind::Colon)
                    } else {
                        self.advance(1);
                        self.create(TokenKind::ColonSlash)
                    }
                }
                b':' => {
                    self.advance(1);
                    self.create(TokenKind::DoubleColon)
                }
                _ => self.create(TokenKind::Colon),
            },
            b';' => self.create(TokenKind::Semicolon),
            b'<' => match self.peek(0) {
                b'=' => {
                    self.advance(1);
                    self.create(TokenKind::LessThanEquals)
                }
                b'-' if self.peek(1) == b'>' => {
                    self.advance(2);
                    self.create(TokenKind::LessThanMinusArrow)
                }
                b'<' => {
                    self.advance(1);
                    match self.peek(0) {
                        b'<' => {
                            if self.peek(1) == b'=' {
                                self.advance(2);
                                self.create(TokenKind::TripleLeftShiftEqual)
                            } else {
                                self.advance(1);
                                self.create(TokenKind::TripleLeftShift)
                            }
                        }
                        b'=' => {
                            self.advance(1);
                            self.create(TokenKind::LeftShiftEqual)
                        }
                        _ => self.create(TokenKind::LeftShift),
                    }
                }
                _ => self.create(TokenKind::LessThan),
            },
            b'=' => match self.peek(0) {
                b'=' => {
                    self.advance(1);
                    match self.peek(0) {
                        b'=' => {
                            self.advance(1);
                            self.create(TokenKind::TripleEquals)
                        }
                        b'?' => {
                            self.advance(1);
                            self.create(TokenKind::DoubleEqualsQuestion)
                        }
                        _ => self.create(TokenKind::DoubleEquals),
                    }
                }
                b'>' => {
                    self.advance(1);
                    self.create(TokenKind::EqualsArrow)
                }
                _ => self.create(TokenKind::Equals),
            },
            b'>' => match self.peek(0) {
                b'=' => {
                    self.advance(1);
                    self.create(TokenKind::GreaterThanEquals)
                }
                b'>' => {
                    self.advance(1);
                    match self.peek(0) {
                        b'>' => {
                            if self.peek(1) == b'=' {
                                self.advance(2);
                                self.create(TokenKind::TripleRightShiftEqual)
                            } else {
                                self.advance(1);
                                self.create(TokenKind::TripleRightShift)
                            }
                        }
                        b'=' => {
                            self.advance(1);
                            self.create(TokenKind::RightShiftEqual)
                        }
                        _ => self.create(TokenKind::RightShift),
                    }
                }
                _ => self.create(TokenKind::GreaterThan),
            },
            b'?' => self.create(TokenKind::Question),
            b'@' => {
                if self.consume(b'@') {
                    self.create(TokenKind::DoubleAt)
                } else {
                    self.create(TokenKind::At)
                }
            }
            b'A'..=b'Z' | b'a'..=b'z' | b'_' => {
                self.scan_identifier();
                let kind = LexerFacts::lookup_keyword(self.lexeme(), keyword_version)
                    .unwrap_or(TokenKind::Identifier);
                self.create(kind)
            }
            b'[' => self.create(TokenKind::OpenBracket),
            b'\\' => self.lex_escape_sequence(false),
            b']' => self.create(TokenKind::CloseBracket),
            b'^' => match self.peek(0) {
                b'~' => {
                    self.advance(1);
                    self.create(TokenKind::XorTilde)
                }
                b'=' => {
                    self.advance(1);
                    self.create(TokenKind::XorEqual)
                }
                _ => self.create(TokenKind::Xor),
            },
            b'`' => match self.peek(0) {
                b'"' => {
                    self.advance(1);
                    if self.peek(0) == b'"' && self.peek(1) == b'"' {
                        self.advance(2);
                        self.create(TokenKind::MacroTripleQuote)
                    } else {
                        self.create(TokenKind::MacroQuote)
                    }
                }
                b'`' => {
                    self.advance(1);
                    self.create(TokenKind::MacroPaste)
                }
                b'\\' if self.peek(1) == b'`' && self.peek(2) == b'"' => {
                    self.advance(3);
                    self.create(TokenKind::MacroEscapedQuote)
                }
                _ => self.lex_directive(),
            },
            b'{' => self.create(TokenKind::OpenBrace),
            b'|' => match self.peek(0) {
                b'|' => {
                    self.advance(1);
                    self.create(TokenKind::DoubleOr)
                }
                b'-' if self.peek(1) == b'>' => {
                    self.advance(2);
                    self.create(TokenKind::OrMinusArrow)
                }
                b'=' => {
                    if self.peek(1) == b'>' {
                        self.advance(2);
                        self.create(TokenKind::OrEqualsArrow)
                    } else {
                        self.advance(1);
                        self.create(TokenKind::OrEqual)
                    }
                }
                _ => self.create(TokenKind::Or),
            },
            b'}' => self.create(TokenKind::CloseBrace),
            b'~' => match self.peek(0) {
                b'&' => {
                    self.advance(1);
                    self.create(TokenKind::TildeAnd)
                }
                b'|' => {
                    self.advance(1);
                    self.create(TokenKind::TildeOr)
                }
                b'^' => {
                    self.advance(1);
                    self.create(TokenKind::TildeXor)
                }
                _ => self.create(TokenKind::Tilde),
            },
            _ => {
                self.error_count += 1;
                if is_ascii(c) {
                    self.add_diag(DiagCode::NonPrintableChar, self.mark_pos);
                } else {
                    self.add_diag(DiagCode::UTF8Char, self.mark_pos);
                    while !self.at_end() && !is_ascii(self.peek(0)) {
                        self.advance(1);
                    }
                }
                self.create(TokenKind::Unknown)
            }
        }
    }

    fn scan_identifier(&mut self) {
        while !self.at_end() && is_identifier_char(self.peek(0)) {
            self.advance(1);
        }
    }

    fn lex_dollar_sign(&mut self) -> Token {
        self.scan_identifier();
        if self.pos - self.mark_pos == 1 {
            return self.create(TokenKind::Dollar);
        }
        let text = self.lexeme();
        let sys_kw = LexerFacts::get_system_keyword_kind(text);
        if sys_kw != TokenKind::Unknown {
            return self.create(sys_kw);
        }
        let known = KnownSystemName::from_str(text);
        self.create_with_value(TokenKind::SystemIdentifier, TokenValue::SystemName(known))
    }

    fn lex_directive(&mut self) -> Token {
        if self.peek(0) == b'\\' {
            self.advance(1);
            return self.lex_escape_sequence(true);
        }
        self.scan_identifier();
        if self.pos - self.mark_pos == 1 {
            return self.create(TokenKind::Unknown);
        }
        let name = &self.source[self.mark_pos + 1..self.pos];
        let dir = LexerFacts::get_directive_kind(name, self.options.enable_legacy_protect);
        self.create_with_value(TokenKind::Directive, TokenValue::Directive(dir))
    }

    fn lex_escape_sequence(&mut self, is_macro_name: bool) -> Token {
        let mut c = self.peek(0);
        if self.at_end() || is_whitespace(c) {
            if self.options.allow_macro_trailing_space {
                let mut offset = 0;
                while matches!(c, b' ' | b'\t') {
                    offset += 1;
                    c = self.peek(offset);
                }
            }
            if is_newline(c) {
                return self.create(TokenKind::LineContinuation);
            }
            return self.create(TokenKind::Unknown);
        }

        while !self.at_end() && is_valid_escaped_id_char(self.peek(0)) {
            self.advance(1);
        }

        if is_macro_name {
            return self.create_with_value(
                TokenKind::Directive,
                TokenValue::Directive(SyntaxKind::MacroUsage),
            );
        }

        let val = self.lexeme()[1..].to_string();
        self.create_with_value(TokenKind::Identifier, TokenValue::Text(val))
    }

    fn lex_string_literal(&mut self) -> Token {
        let mut triple_quoted = false;
        if self.peek(0) == b'"' && self.peek(1) == b'"' {
            if self.options.language_version < LanguageVersion::V1800_2023 {
                let ver = if self.options.language_version == LanguageVersion::V1364_2005 {
                    "1364-2005"
                } else {
                    "1800-2017"
                };
                self.diagnostics
                    .add(
                        DiagCode::WrongLanguageVersion,
                        SourceLocation::new(self.buffer_id, self.mark_pos),
                    )
                    .args
                    .push(ver.into());
            }
            triple_quoted = true;
            self.advance(2);
        }

        let mut value = String::new();
        while !self.at_end() {
            let offset = self.pos;
            let c = self.peek(0);
            if c == b'\\' {
                self.advance(1);
                if self.at_end() {
                    self.add_diag(DiagCode::ExpectedClosingQuote, offset);
                    break;
                }
                let esc = self.peek(0);
                self.advance(1);
                match esc {
                    b'n' => value.push('\n'),
                    b't' => value.push('\t'),
                    b'\\' => value.push('\\'),
                    b'"' => value.push('"'),
                    b'v' => value.push('\x0b'),
                    b'f' => value.push('\x0c'),
                    b'a' => value.push('\x07'),
                    b'\n' => {}
                    b'\r' => {
                        self.consume(b'\n');
                    }
                    b'0'..=b'7' => {
                        let mut code = get_digit_value(esc) as u32;
                        if !self.at_end() && is_octal_digit(self.peek(0)) {
                            code = code * 8 + get_digit_value(self.peek(0)) as u32;
                            self.advance(1);
                            if !self.at_end() && is_octal_digit(self.peek(0)) {
                                code = code * 8 + get_digit_value(self.peek(0)) as u32;
                                self.advance(1);
                            }
                        }
                        if code > 255 {
                            self.add_diag(DiagCode::OctalEscapeCodeTooBig, offset);
                        } else {
                            value.push(code as u8 as char);
                        }
                    }
                    b'x' => {
                        if self.at_end() || !is_hex_digit(self.peek(0)) {
                            self.add_diag(DiagCode::InvalidHexEscapeCode, offset);
                            value.push('x');
                        } else {
                            let mut code = get_hex_digit_value(self.peek(0)) as u32;
                            self.advance(1);
                            if !self.at_end() && is_hex_digit(self.peek(0)) {
                                code = code * 16 + get_hex_digit_value(self.peek(0)) as u32;
                                self.advance(1);
                            }
                            value.push(code as u8 as char);
                        }
                    }
                    other => {
                        let code = if other == b'%' {
                            DiagCode::NonstandardEscapeCode
                        } else {
                            DiagCode::UnknownEscapeCode
                        };
                        self.diagnostics
                            .add(code, SourceLocation::new(self.buffer_id, offset))
                            .args
                            .push((other as char).into());
                        value.push(other as char);
                    }
                }
            } else if c == b'"' {
                if triple_quoted {
                    if self.peek(1) == b'"' && self.peek(2) == b'"' {
                        self.advance(3);
                        break;
                    } else {
                        self.advance(1);
                        value.push('"');
                    }
                } else {
                    self.advance(1);
                    break;
                }
            } else if is_newline(c) && !triple_quoted {
                self.add_diag(DiagCode::ExpectedClosingQuote, offset);
                break;
            } else if c == 0 {
                self.error_count += 1;
                self.add_diag(DiagCode::EmbeddedNull, offset);
                self.advance(1);
            } else {
                let ch = self.source[self.pos..].chars().next().unwrap();
                value.push(ch);
                self.advance(ch.len_utf8());
            }
        }

        if self.at_end() && !self.lexeme().ends_with('"') {
            self.add_diag(DiagCode::ExpectedClosingQuote, self.pos);
        }

        self.create_with_value(TokenKind::StringLiteral, TokenValue::Text(value))
    }

    fn lex_apostrophe(&mut self) -> Token {
        match self.peek(0) {
            b'0' => {
                self.advance(1);
                self.create_with_value(TokenKind::UnbasedUnsizedLiteral, TokenValue::Bit(Logic::Zero))
            }
            b'1' => {
                self.advance(1);
                self.create_with_value(TokenKind::UnbasedUnsizedLiteral, TokenValue::Bit(Logic::One))
            }
            b'x' | b'X' => {
                self.advance(1);
                self.create_with_value(TokenKind::UnbasedUnsizedLiteral, TokenValue::Bit(Logic::X))
            }
            b'z' | b'Z' => {
                self.advance(1);
                self.create_with_value(TokenKind::UnbasedUnsizedLiteral, TokenValue::Bit(Logic::Z))
            }
            b's' | b'S' => {
                self.advance(1);
                let base = if let Some(b) = literal_base_from_byte(self.peek(0)) {
                    self.advance(1);
                    b
                } else {
                    LiteralBase::Decimal
                };
                self.create_with_value(TokenKind::IntegerBase, TokenValue::Base(base, true))
                    .with_numeric_flags(NumericTokenFlags {
                        base: Some(base),
                        is_signed: true,
                        unit: None,
                        out_of_range: false,
                    })
            }
            c => {
                if let Some(base) = literal_base_from_byte(c) {
                    self.advance(1);
                    self.create_with_value(TokenKind::IntegerBase, TokenValue::Base(base, false))
                        .with_numeric_flags(NumericTokenFlags {
                            base: Some(base),
                            is_signed: false,
                            unit: None,
                            out_of_range: false,
                        })
                } else {
                    self.create(TokenKind::Apostrophe)
                }
            }
        }
    }

    fn lex_numeric_literal(&mut self) -> Token {
        // Check for "1step" keyword
        if self.source[self.pos..].starts_with("1step") {
            let after = self.peek(5);
            if !is_identifier_char(after) {
                self.advance(5);
                return self.create(TokenKind::OneStep);
            }
        }

        let num_start = self.pos;
        while !self.at_end() && (is_decimal_digit(self.peek(0)) || self.peek(0) == b'_') {
            self.advance(1);
        }

        let mut is_float = false;
        let mut float_str = String::new();

        // Fractional part
        if self.peek(0) == b'.' {
            // Only consume '.' as decimal point if followed by a digit (Wait: in SV `1.foo` isn't valid,
            // and upstream consumes `.` unconditionally in lexNumericLiteral unless... let's check!)
            // Upstream Lexer.cpp line 1060 consumes '.' unconditionally!
            is_float = true;
            for b in self.source[num_start..self.pos].bytes() {
                if b != b'_' {
                    float_str.push(b as char);
                }
            }
            self.advance(1);
            float_str.push('.');
            let mut any_frac = false;
            while !self.at_end() {
                let b = self.peek(0);
                if b == b'_' {
                    self.advance(1);
                } else if is_decimal_digit(b) {
                    any_frac = true;
                    float_str.push(b as char);
                    self.advance(1);
                } else {
                    break;
                }
            }
            if !any_frac {
                float_str.push('0');
            }
        }

        // Exponent or time suffix
        let mut time_unit = None;
        let c = self.peek(0);
        if c == b'e' || c == b'E' {
            let mut idx = 1usize;
            let mut exp_str = String::from("e");
            let mut ec = self.peek(idx);
            if ec == b'+' || ec == b'-' {
                exp_str.push(ec as char);
                idx += 1;
                ec = self.peek(idx);
            }
            let mut any_exp = false;
            while self.pos + idx < self.bytes.len() {
                if ec == b'_' {
                    idx += 1;
                    ec = self.peek(idx);
                } else if is_decimal_digit(ec) {
                    any_exp = true;
                    exp_str.push(ec as char);
                    idx += 1;
                    ec = self.peek(idx);
                } else {
                    break;
                }
            }
            if any_exp || is_float {
                if !is_float {
                    for b in self.source[num_start..self.pos].bytes() {
                        if b != b'_' {
                            float_str.push(b as char);
                        }
                    }
                    is_float = true;
                }
                self.advance(idx);
                float_str.push_str(&exp_str);
                if !any_exp {
                    float_str.push('1');
                }
            }
        } else {
            let digits_end = self.pos;
            time_unit = self.lex_time_unit();
            if time_unit.is_some() && !is_float {
                for b in self.source[num_start..digits_end].bytes() {
                    if b != b'_' {
                        float_str.push(b as char);
                    }
                }
                is_float = true;
            }
        }

        if is_float {
            let val: f64 = float_str.parse().unwrap_or(0.0);
            let out_of_range = val.is_infinite();
            if let Some(unit) = time_unit {
                return self
                    .create_with_value(TokenKind::TimeLiteral, TokenValue::Time(val, unit))
                    .with_numeric_flags(NumericTokenFlags {
                        base: None,
                        is_signed: false,
                        unit: Some(unit),
                        out_of_range,
                    });
            }
            return self
                .create_with_value(TokenKind::RealLiteral, TokenValue::Real(val))
                .with_numeric_flags(NumericTokenFlags {
                    base: None,
                    is_signed: false,
                    unit: None,
                    out_of_range,
                });
        }

        let sv_int = NumberParser::parse_simple_decimal(self.lexeme());
        self.create_with_value(TokenKind::IntegerLiteral, TokenValue::Int(sv_int))
    }

    fn lex_time_unit(&mut self) -> Option<TimeUnit> {
        let unit = match self.peek(0) {
            b's' => {
                self.advance(1);
                Some(TimeUnit::Seconds)
            }
            b'm' if self.peek(1) == b's' => {
                self.advance(2);
                Some(TimeUnit::Milliseconds)
            }
            b'u' if self.peek(1) == b's' => {
                self.advance(2);
                Some(TimeUnit::Microseconds)
            }
            b'n' if self.peek(1) == b's' => {
                self.advance(2);
                Some(TimeUnit::Nanoseconds)
            }
            b'p' if self.peek(1) == b's' => {
                self.advance(2);
                Some(TimeUnit::Picoseconds)
            }
            b'f' if self.peek(1) == b's' => {
                self.advance(2);
                Some(TimeUnit::Femtoseconds)
            }
            _ => None,
        };
        unit
    }
}

fn literal_base_from_byte(b: u8) -> Option<LiteralBase> {
    match b {
        b'b' | b'B' => Some(LiteralBase::Binary),
        b'o' | b'O' => Some(LiteralBase::Octal),
        b'd' | b'D' => Some(LiteralBase::Decimal),
        b'h' | b'H' => Some(LiteralBase::Hex),
        _ => None,
    }
}

/// Convenience helper: lex an entire string with default options.
pub fn lex_text(text: &str) -> (Vec<Token>, Diagnostics) {
    let mut sm = SourceManager::new();
    let buf = sm.assign_text(text);
    let mut diags = Diagnostics::new();
    let mut lexer = Lexer::from_buffer(&buf, &mut diags, LexerOptions::default());
    let mut tokens = Vec::new();
    loop {
        let tok = lexer.lex();
        let eof = tok.kind == TokenKind::EndOfFile;
        tokens.push(tok);
        if eof {
            break;
        }
    }
    (tokens, diags)
}
