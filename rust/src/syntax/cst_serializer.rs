//! Concrete Syntax Tree JSON serializer matching upstream slang::syntax::CSTSerializer.

use crate::parsing::{Token, Trivia, TriviaKind};
use crate::syntax::syntax_kind::SyntaxKind;
use crate::syntax::syntax_node::{
    SeparatedSyntaxList, SyntaxChild, SyntaxElement, SyntaxList, SyntaxNodeLike, TokenList,
};
use crate::text::{JsonWriter, SourceLocation, SourceManager};

/// Controls how much token and trivia detail is emitted in CST JSON output.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CSTJsonMode {
    Full,
    NoWhitespace,
    SimpleTrivia,
    NoTrivia,
    SimpleTokens,
}

impl CSTJsonMode {
    pub fn from_str(s: &str) -> Option<Self> {
        match s {
            "full" => Some(Self::Full),
            "no-whitespace" => Some(Self::NoWhitespace),
            "simple-trivia" => Some(Self::SimpleTrivia),
            "no-trivia" => Some(Self::NoTrivia),
            "simple-tokens" => Some(Self::SimpleTokens),
            _ => None,
        }
    }
}

pub struct CSTSerializer<'a> {
    writer: &'a mut JsonWriter,
    mode: CSTJsonMode,
}

impl<'a> CSTSerializer<'a> {
    pub fn new(writer: &'a mut JsonWriter, mode: CSTJsonMode) -> Self {
        Self { writer, mode }
    }

    pub fn serialize_tree<T: SyntaxNodeLike>(
        &mut self,
        root: &T,
        source_manager: Option<&SourceManager>,
    ) {
        self.writer.start_object();
        self.writer.write_property_raw("kind");
        self.writer.write_str_raw("SyntaxTree");
        self.writer.write_property_raw("root");
        self.serialize_node(root, source_manager);
        self.writer.end_object();
    }

    pub fn serialize_node<T: SyntaxNodeLike>(
        &mut self,
        node: &T,
        source_manager: Option<&SourceManager>,
    ) {
        let has_expansions = source_manager.is_some_and(|sm| sm.has_expansions());
        let mut visitor = CSTJsonVisitor {
            writer: self.writer,
            mode: self.mode,
            source_manager,
            has_expansions,
        };
        node.write_cst_json(&mut visitor);
    }
}

pub struct CSTJsonVisitor<'a> {
    writer: &'a mut JsonWriter,
    mode: CSTJsonMode,
    source_manager: Option<&'a SourceManager>,
    has_expansions: bool,
}

impl<'a> CSTJsonVisitor<'a> {
    #[inline]
    pub fn start_node(&mut self, kind: SyntaxKind) {
        self.writer.start_object();
        self.writer.write_property_raw("kind");
        self.writer.write_str_raw(kind.as_str());
    }

    #[inline]
    pub fn end_node(&mut self) {
        self.writer.end_object();
    }

    pub fn write_invalid_node(&mut self, children: &[SyntaxChild]) {
        self.start_node(SyntaxKind::Unknown);
        self.writer.write_property_raw("children");
        self.writer.start_array();
        for child in children {
            match child {
                SyntaxChild::Node(n) => n.write_cst_json(self),
                SyntaxChild::Token(t) => {
                    if t.is_valid() {
                        self.write_token_value(t);
                    }
                }
            }
        }
        self.writer.end_array();
        self.end_node();
    }

    #[inline]
    pub fn write_token(&mut self, name: &str, token: &Token) {
        if token.raw_text().is_empty() {
            if matches!(self.mode, CSTJsonMode::SimpleTokens | CSTJsonMode::NoTrivia) {
                return;
            }
            if token.trivia().is_empty() {
                return;
            }
        }
        self.writer.write_property_raw(name);
        self.write_token_value(token);
    }

    #[inline]
    pub fn write_node<T: SyntaxNodeLike>(&mut self, name: &str, node: &T) {
        self.writer.write_property_raw(name);
        node.write_cst_json(self);
    }

    #[inline]
    pub fn write_optional_node<T: SyntaxNodeLike>(&mut self, name: &str, node: Option<&T>) {
        if let Some(n) = node {
            self.writer.write_property_raw(name);
            n.write_cst_json(self);
        }
    }

    #[inline]
    pub fn write_token_list(&mut self, name: &str, list: &TokenList) {
        if list.is_empty() {
            return;
        }
        self.writer.write_property_raw(name);
        self.writer.start_array();
        for tok in list {
            self.write_token_value(tok);
        }
        self.writer.end_array();
    }

    #[inline]
    pub fn write_syntax_list<T: SyntaxNodeLike>(&mut self, name: &str, list: &SyntaxList<T>) {
        if list.is_empty() {
            return;
        }
        self.writer.write_property_raw(name);
        self.writer.start_array();
        for item in &list.items {
            item.write_cst_json(self);
        }
        self.writer.end_array();
    }

    #[inline]
    pub fn write_separated_syntax_list<T: SyntaxNodeLike>(
        &mut self,
        name: &str,
        list: &SeparatedSyntaxList<T>,
    ) {
        if list.is_empty() {
            return;
        }
        self.writer.write_property_raw(name);
        self.writer.start_array();
        for elem in &list.elements {
            match elem {
                SyntaxElement::Node(n) => n.write_cst_json(self),
                SyntaxElement::Token(tok) => self.write_token_value(tok),
            }
        }
        self.writer.end_array();
    }

    #[inline]
    fn is_expanded_loc(&self, loc: SourceLocation) -> bool {
        self.has_expansions
            && self
                .source_manager
                .is_some_and(|sm| sm.is_preprocessed_loc(loc))
    }

    #[inline]
    fn should_write_trivia(&self, trivia: &Trivia) -> bool {
        if self.mode != CSTJsonMode::NoWhitespace {
            return true;
        }
        !matches!(trivia.kind, TriviaKind::Whitespace | TriviaKind::EndOfLine)
    }

    #[inline]
    fn write_trivia(&mut self, trivia: &Trivia, expanded: bool) {
        self.writer.start_object();
        self.writer.write_property_raw("kind");
        self.writer.write_str_raw(trivia.kind.as_str());

        if expanded {
            self.writer.write_property_raw("fromExpansion");
            self.writer.write_bool(true);
        }

        match trivia.kind {
            TriviaKind::Directive | TriviaKind::SkippedSyntax => {
                if let Some(node) = trivia.syntax() {
                    self.writer.write_property_raw("syntax");
                    node.write_cst_json(self);
                }
            }
            TriviaKind::SkippedTokens => {
                self.writer.write_property_raw("tokens");
                self.writer.start_array();
                for tok in trivia.skipped_tokens() {
                    self.write_token_value(tok);
                }
                self.writer.end_array();
            }
            _ => {
                self.writer.write_property_raw("text");
                self.writer.write_str(trivia.raw_text());
            }
        }
        self.writer.end_object();
    }

    fn write_trivia_list(&mut self, trivia: &[Trivia], parent_expanded: bool) {
        if !self.has_expansions {
            for t in trivia {
                if self.should_write_trivia(t) {
                    self.write_trivia(t, false);
                }
            }
            return;
        }
        let mut group_start = 0usize;
        for i in 0..trivia.len() {
            if let Some(loc) = trivia[i].explicit_location() {
                let expanded = self.is_expanded_loc(loc);
                for t in &trivia[group_start..=i] {
                    if self.should_write_trivia(t) {
                        self.write_trivia(t, expanded);
                    }
                }
                group_start = i + 1;
            }
        }
        for t in &trivia[group_start..] {
            if self.should_write_trivia(t) {
                self.write_trivia(t, parent_expanded);
            }
        }
    }

    fn write_token_value(&mut self, token: &Token) {
        if self.mode == CSTJsonMode::SimpleTokens {
            self.writer.write_str(token.raw_text());
            return;
        }

        self.writer.start_object();
        self.writer.write_property_raw("kind");
        self.writer.write_str_raw(token.kind.as_str());
        self.writer.write_property_raw("text");
        self.writer.write_str(token.raw_text());

        let expanded = self.is_expanded_loc(token.location());
        if expanded {
            self.writer.write_property_raw("fromExpansion");
            self.writer.write_bool(true);
        }

        if !token.trivia().is_empty() {
            match self.mode {
                CSTJsonMode::Full => {
                    self.writer.write_property_raw("trivia");
                    self.writer.start_array();
                    self.write_trivia_list(token.trivia(), expanded);
                    self.writer.end_array();
                }
                CSTJsonMode::NoWhitespace => {
                    if token.trivia().iter().any(|t| self.should_write_trivia(t)) {
                        self.writer.write_property_raw("trivia");
                        self.writer.start_array();
                        self.write_trivia_list(token.trivia(), expanded);
                        self.writer.end_array();
                    }
                }
                CSTJsonMode::SimpleTrivia => {
                    self.writer.write_property_raw("trivia");
                    let mut text = String::new();
                    for t in token.trivia() {
                        text.push_str(&t.to_text());
                    }
                    self.writer.write_str(&text);
                }
                CSTJsonMode::NoTrivia | CSTJsonMode::SimpleTokens => {}
            }
        }

        self.writer.end_object();
    }
}
