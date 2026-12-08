//! Lossless Concrete Syntax Tree printer matching vfe::syntax::SyntaxPrinter.

use crate::parsing::{Token, Trivia, TriviaData, TriviaKind};
use crate::syntax::syntax_node::SyntaxNodeLike;
use crate::text::SourceManager;

#[derive(Debug, Clone)]
pub struct SyntaxPrinter<'a> {
    buf: String,
    source_manager: Option<&'a SourceManager>,
    include_trivia: bool,
    include_missing: bool,
    include_skipped: bool,
    include_directives: bool,
    include_comments: bool,
    expand_macros: bool,
    expand_includes: bool,
    squashed_newlines: bool,
}

impl Default for SyntaxPrinter<'_> {
    fn default() -> Self {
        Self::new()
    }
}

impl<'a> SyntaxPrinter<'a> {
    pub fn new() -> Self {
        Self {
            buf: String::new(),
            source_manager: None,
            include_trivia: true,
            include_missing: false,
            include_skipped: true,
            include_directives: true,
            include_comments: true,
            expand_macros: false,
            expand_includes: false,
            squashed_newlines: false,
        }
    }

    pub fn with_source_manager(source_manager: &'a SourceManager) -> Self {
        let mut p = Self::new();
        p.buf = String::with_capacity(source_manager.total_source_len());
        p.source_manager = Some(source_manager);
        p
    }

    pub fn set_include_trivia(&mut self, include: bool) -> &mut Self {
        self.include_trivia = include;
        self
    }

    pub fn set_include_missing(&mut self, include: bool) -> &mut Self {
        self.include_missing = include;
        self
    }

    pub fn set_include_skipped(&mut self, include: bool) -> &mut Self {
        self.include_skipped = include;
        self
    }

    pub fn set_include_directives(&mut self, include: bool) -> &mut Self {
        self.include_directives = include;
        self
    }

    pub fn set_include_comments(&mut self, include: bool) -> &mut Self {
        self.include_comments = include;
        self
    }

    pub fn set_expand_macros(&mut self, expand: bool) -> &mut Self {
        self.expand_macros = expand;
        self
    }

    pub fn set_expand_includes(&mut self, expand: bool) -> &mut Self {
        self.expand_includes = expand;
        self
    }

    pub fn set_squash_newlines(&mut self, squash: bool) -> &mut Self {
        self.squashed_newlines = squash;
        self
    }

    pub fn print<T: SyntaxNodeLike>(&mut self, node: &T) -> &mut Self {
        node.print(self);
        self
    }

    fn should_print_token(&self, token: &Token) -> bool {
        let Some(sm) = self.source_manager else {
            return true;
        };
        let loc = token.location();
        if !self.expand_macros && sm.is_macro_loc(loc) {
            return false;
        }
        if !self.expand_includes && sm.is_included_file_loc(loc) {
            return false;
        }
        true
    }

    pub fn print_token(&mut self, token: &Token) {
        if token.is_empty() {
            return;
        }
        let print_tok = self.should_print_token(token);
        if self.include_trivia {
            for t in token.trivia() {
                // Always print directives attached to expanded tokens (e.g., `MacroUsage`, `IncludeDirective`),
                // while skipping macro-internal whitespace/comments when `expand_macros` is false.
                if print_tok
                    || matches!(
                        t.kind,
                        TriviaKind::Directive
                            | TriviaKind::SkippedTokens
                            | TriviaKind::SkippedSyntax
                            | TriviaKind::DisabledText
                    )
                {
                    self.print_trivia(t);
                }
            }
        }
        if print_tok && (!token.is_missing() || self.include_missing) {
            self.buf.push_str(token.raw_text());
        }
    }

    pub fn print_trivia(&mut self, trivia: &Trivia) {
        match trivia.kind {
            TriviaKind::LineComment | TriviaKind::BlockComment => {
                if !self.include_comments {
                    return;
                }
            }
            TriviaKind::Directive => {
                if !self.include_directives {
                    return;
                }
            }
            TriviaKind::SkippedTokens | TriviaKind::SkippedSyntax | TriviaKind::DisabledText => {
                if !self.include_skipped {
                    return;
                }
            }
            TriviaKind::EndOfLine => {
                if self.squashed_newlines {
                    self.buf.push(' ');
                    return;
                }
            }
            _ => {}
        }

        match &trivia.data {
            TriviaData::RawText(s) => self.buf.push_str(s),
            TriviaData::SkippedTokens(toks) => {
                for tok in toks {
                    self.print_token(tok);
                }
            }
            TriviaData::Syntax(node) => {
                node.print(self);
            }
        }
    }

    pub fn as_str(&self) -> &str {
        &self.buf
    }

    pub fn into_string(self) -> String {
        self.buf
    }

    pub fn print_node<T: SyntaxNodeLike>(node: &T) -> String {
        let mut p = Self::new();
        p.print(node);
        p.into_string()
    }

    pub fn print_node_with_source<T: SyntaxNodeLike>(node: &T, sm: &'a SourceManager) -> String {
        let mut p = Self::with_source_manager(sm);
        p.print(node);
        p.into_string()
    }
}
