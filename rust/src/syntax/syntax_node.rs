//! Core CST container types: SyntaxList, SeparatedSyntaxList, TokenList, SyntaxChild, SyntaxNodeLike.

use crate::parsing::Token;
use crate::syntax::all_syntax::SyntaxNode;
use crate::syntax::cst_serializer::CSTJsonVisitor;
use crate::syntax::syntax_kind::SyntaxKind;
use crate::syntax::syntax_printer::SyntaxPrinter;
use crate::text::SourceRange;

pub type TokenList = Vec<Token>;

/// An element of a `SeparatedSyntaxList<T>`: either a syntax node or a separator token.
#[derive(Debug, Clone)]
pub enum SyntaxElement<T> {
    Node(T),
    Token(Token),
}

/// A child of a generic or invalid syntax node.
#[derive(Debug, Clone)]
pub enum SyntaxChild {
    Node(Box<SyntaxNode>),
    Token(Token),
}

/// A homogeneous list of syntax nodes.
#[derive(Debug, Clone)]
pub struct SyntaxList<T> {
    pub items: Vec<T>,
}

impl<T> Default for SyntaxList<T> {
    fn default() -> Self {
        Self { items: Vec::new() }
    }
}

impl<T> SyntaxList<T> {
    pub fn empty() -> Self {
        Self { items: Vec::new() }
    }

    pub fn new(items: Vec<T>) -> Self {
        Self { items }
    }

    pub fn is_empty(&self) -> bool {
        self.items.is_empty()
    }

    pub fn len(&self) -> usize {
        self.items.len()
    }

    pub fn push(&mut self, item: T) {
        self.items.push(item);
    }

    pub fn iter(&self) -> std::slice::Iter<'_, T> {
        self.items.iter()
    }
}

impl<T> From<Vec<T>> for SyntaxList<T> {
    fn from(items: Vec<T>) -> Self {
        Self { items }
    }
}

/// A token-separated list of syntax nodes (e.g., comma-separated expressions or ports).
/// Stores alternating `Node(T)` and `Token(separator)` elements faithfully for lossless CSTs.
#[derive(Debug, Clone)]
pub struct SeparatedSyntaxList<T> {
    pub elements: Vec<SyntaxElement<T>>,
}

impl<T> Default for SeparatedSyntaxList<T> {
    fn default() -> Self {
        Self {
            elements: Vec::new(),
        }
    }
}

impl<T> SeparatedSyntaxList<T> {
    pub fn empty() -> Self {
        Self {
            elements: Vec::new(),
        }
    }

    pub fn new(elements: Vec<SyntaxElement<T>>) -> Self {
        Self { elements }
    }

    pub fn is_empty(&self) -> bool {
        self.elements.is_empty()
    }

    pub fn len(&self) -> usize {
        self.elements.len()
    }

    pub fn node_count(&self) -> usize {
        self.elements
            .iter()
            .filter(|e| matches!(e, SyntaxElement::Node(_)))
            .count()
    }

    pub fn nodes(&self) -> impl Iterator<Item = &T> {
        self.elements.iter().filter_map(|e| match e {
            SyntaxElement::Node(n) => Some(n),
            SyntaxElement::Token(_) => None,
        })
    }

    pub fn push_node(&mut self, node: T) {
        self.elements.push(SyntaxElement::Node(node));
    }

    pub fn push_token(&mut self, token: Token) {
        self.elements.push(SyntaxElement::Token(token));
    }
}

/// Common interface implemented by `SyntaxNode` and every concrete generated `*Syntax` struct.
pub trait SyntaxNodeLike {
    fn kind(&self) -> SyntaxKind;
    fn write_cst_json(&self, visitor: &mut CSTJsonVisitor<'_>);
    fn print(&self, printer: &mut SyntaxPrinter<'_>);
    fn first_token(&self) -> Option<&Token>;
    fn last_token(&self) -> Option<&Token>;

    fn source_range(&self) -> SourceRange {
        match (self.first_token(), self.last_token()) {
            (Some(first), Some(last)) => SourceRange::new(first.location(), last.range().end()),
            _ => SourceRange::NO_LOCATION,
        }
    }

    fn to_source_string(&self) -> String {
        let mut printer = SyntaxPrinter::new();
        self.print(&mut printer);
        printer.into_string()
    }
}
