//! Token and Trivia data structures matching upstream slang::parsing::Token.
//! Uses zero-allocation static slices for common whitespace/newline trivia and fixed token texts,
//! and O(1)-cloneable Arc<str> / Arc<[Trivia]> for interned identifiers and macro expansions.

use std::borrow::Cow;
use std::fmt;
use std::ops::Deref;
use std::sync::Arc;

use crate::numeric::{Logic, SVInt, TimeUnit};
use crate::parsing::token_kind::{KnownSystemName, TokenKind, TriviaKind};
use crate::syntax::all_syntax::SyntaxNode;
use crate::syntax::syntax_kind::SyntaxKind;
use crate::syntax::syntax_node::SyntaxNodeLike;
use crate::text::{SourceLocation, SourceRange};

/// Copy-on-static / O(1)-cloneable token text string.
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub enum TokenStr {
    Static(&'static str),
    Shared(Arc<str>),
}

impl Default for TokenStr {
    #[inline]
    fn default() -> Self {
        Self::Static("")
    }
}

impl TokenStr {
    #[inline]
    pub fn as_str(&self) -> &str {
        match self {
            Self::Static(s) => s,
            Self::Shared(s) => s.as_ref(),
        }
    }
}

impl Deref for TokenStr {
    type Target = str;
    #[inline]
    fn deref(&self) -> &str {
        self.as_str()
    }
}

impl AsRef<str> for TokenStr {
    #[inline]
    fn as_ref(&self) -> &str {
        self.as_str()
    }
}

impl fmt::Display for TokenStr {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

impl PartialEq<&str> for TokenStr {
    #[inline]
    fn eq(&self, other: &&str) -> bool {
        self.as_str() == *other
    }
}

impl PartialEq<str> for TokenStr {
    #[inline]
    fn eq(&self, other: &str) -> bool {
        self.as_str() == other
    }
}

impl From<&'static str> for TokenStr {
    #[inline]
    fn from(s: &'static str) -> Self {
        Self::Static(s)
    }
}

impl From<String> for TokenStr {
    #[inline]
    fn from(s: String) -> Self {
        if s.is_empty() {
            Self::Static("")
        } else {
            Self::Shared(Arc::from(s))
        }
    }
}

impl From<Arc<str>> for TokenStr {
    #[inline]
    fn from(s: Arc<str>) -> Self {
        Self::Shared(s)
    }
}

impl From<TokenStr> for String {
    #[inline]
    fn from(s: TokenStr) -> Self {
        s.as_str().to_owned()
    }
}

/// Numeric base for integer base tokens (`'b`, `'o`, `'d`, `'h`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum LiteralBase {
    Binary = 0,
    Octal = 1,
    Decimal = 2,
    Hex = 3,
}

/// Flags associated with numeric tokens.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct NumericTokenFlags {
    pub base: Option<LiteralBase>,
    pub is_signed: bool,
    pub unit: Option<TimeUnit>,
    pub out_of_range: bool,
}

/// Semantic value extracted by the lexer for literal/identifier tokens.
#[derive(Debug, Clone, PartialEq)]
pub enum TokenValue {
    None,
    Text(String),
    Int(SVInt),
    Real(f64),
    Bit(Logic),
    Base(LiteralBase, bool),
    Time(f64, TimeUnit),
    SystemName(KnownSystemName),
    Directive(SyntaxKind),
}

/// Payload carried by a Trivia item.
#[derive(Debug, Clone)]
pub enum TriviaData {
    RawText(Cow<'static, str>),
    SkippedTokens(Vec<Token>),
    Syntax(Box<SyntaxNode>),
}

/// Non-token source text (whitespace, comments, directives, disabled text, skipped tokens/syntax)
/// attached as leading trivia to a Token.
#[derive(Debug, Clone)]
pub struct Trivia {
    pub kind: TriviaKind,
    pub data: TriviaData,
    pub explicit_location: Option<SourceLocation>,
}

const fn const_ws(s: &'static str) -> Trivia {
    Trivia {
        kind: TriviaKind::Whitespace,
        data: TriviaData::RawText(Cow::Borrowed(s)),
        explicit_location: None,
    }
}

const fn const_eol(s: &'static str) -> Trivia {
    Trivia {
        kind: TriviaKind::EndOfLine,
        data: TriviaData::RawText(Cow::Borrowed(s)),
        explicit_location: None,
    }
}

static TRIVIA_EMPTY: [Trivia; 0] = [];
static TRIVIA_LF: [Trivia; 1] = [const_eol("\n")];
static TRIVIA_CRLF: [Trivia; 1] = [const_eol("\r\n")];
static TRIVIA_CR: [Trivia; 1] = [const_eol("\r")];
static TRIVIA_TAB: [Trivia; 1] = [const_ws("\t")];

static TRIVIA_SPACES: [[Trivia; 1]; 16] = [
    [const_ws(" ")],
    [const_ws("  ")],
    [const_ws("   ")],
    [const_ws("    ")],
    [const_ws("     ")],
    [const_ws("      ")],
    [const_ws("       ")],
    [const_ws("        ")],
    [const_ws("         ")],
    [const_ws("          ")],
    [const_ws("           ")],
    [const_ws("            ")],
    [const_ws("             ")],
    [const_ws("              ")],
    [const_ws("               ")],
    [const_ws("                ")],
];

static TRIVIA_LF_SPACES: [[Trivia; 2]; 16] = [
    [const_eol("\n"), const_ws(" ")],
    [const_eol("\n"), const_ws("  ")],
    [const_eol("\n"), const_ws("   ")],
    [const_eol("\n"), const_ws("    ")],
    [const_eol("\n"), const_ws("     ")],
    [const_eol("\n"), const_ws("      ")],
    [const_eol("\n"), const_ws("       ")],
    [const_eol("\n"), const_ws("        ")],
    [const_eol("\n"), const_ws("         ")],
    [const_eol("\n"), const_ws("          ")],
    [const_eol("\n"), const_ws("           ")],
    [const_eol("\n"), const_ws("            ")],
    [const_eol("\n"), const_ws("             ")],
    [const_eol("\n"), const_ws("              ")],
    [const_eol("\n"), const_ws("               ")],
    [const_eol("\n"), const_ws("                ")],
];

const STATIC_SPACES: [&str; 16] = [
    " ",
    "  ",
    "   ",
    "    ",
    "     ",
    "      ",
    "       ",
    "        ",
    "         ",
    "          ",
    "           ",
    "            ",
    "             ",
    "              ",
    "               ",
    "                ",
];

impl Trivia {
    pub fn new_text(kind: TriviaKind, text: impl Into<String>) -> Self {
        Self {
            kind,
            data: TriviaData::RawText(Cow::Owned(text.into())),
            explicit_location: None,
        }
    }

    #[inline]
    pub fn new_static_text(kind: TriviaKind, text: &'static str) -> Self {
        Self {
            kind,
            data: TriviaData::RawText(Cow::Borrowed(text)),
            explicit_location: None,
        }
    }

    #[inline]
    pub fn from_whitespace(s: &str) -> Self {
        let b = s.as_bytes();
        if b.len() == 1 {
            if b[0] == b' ' {
                return Self::new_static_text(TriviaKind::Whitespace, " ");
            }
            if b[0] == b'\t' {
                return Self::new_static_text(TriviaKind::Whitespace, "\t");
            }
        } else if !b.is_empty() && b.len() <= 16 && b.iter().all(|&c| c == b' ') {
            return Self::new_static_text(TriviaKind::Whitespace, STATIC_SPACES[b.len() - 1]);
        }
        Self::new_text(TriviaKind::Whitespace, s)
    }

    #[inline]
    pub fn from_newline(s: &str) -> Self {
        match s {
            "\n" => Self::new_static_text(TriviaKind::EndOfLine, "\n"),
            "\r\n" => Self::new_static_text(TriviaKind::EndOfLine, "\r\n"),
            "\r" => Self::new_static_text(TriviaKind::EndOfLine, "\r"),
            _ => Self::new_text(TriviaKind::EndOfLine, s),
        }
    }

    pub fn new_skipped_tokens(tokens: Vec<Token>) -> Self {
        Self {
            kind: TriviaKind::SkippedTokens,
            data: TriviaData::SkippedTokens(tokens),
            explicit_location: None,
        }
    }

    pub fn new_directive(node: SyntaxNode) -> Self {
        Self {
            kind: TriviaKind::Directive,
            data: TriviaData::Syntax(Box::new(node)),
            explicit_location: None,
        }
    }

    pub fn new_skipped_syntax(node: SyntaxNode) -> Self {
        Self {
            kind: TriviaKind::SkippedSyntax,
            data: TriviaData::Syntax(Box::new(node)),
            explicit_location: None,
        }
    }

    pub fn with_location(mut self, loc: SourceLocation) -> Self {
        match &self.data {
            TriviaData::RawText(_) => {
                self.explicit_location = Some(loc);
            }
            _ => {}
        }
        self
    }

    #[inline]
    pub fn explicit_location(&self) -> Option<SourceLocation> {
        match &self.data {
            TriviaData::RawText(_) => self.explicit_location,
            TriviaData::SkippedTokens(toks) => toks.first().map(|t| t.location()),
            TriviaData::Syntax(node) => node.first_token().map(|t| t.location()),
        }
    }

    #[inline]
    pub fn raw_text(&self) -> &str {
        match &self.data {
            TriviaData::RawText(s) => s.as_ref(),
            _ => "",
        }
    }

    pub fn syntax(&self) -> Option<&SyntaxNode> {
        match &self.data {
            TriviaData::Syntax(n) => Some(n.as_ref()),
            _ => None,
        }
    }

    pub fn skipped_tokens(&self) -> &[Token] {
        match &self.data {
            TriviaData::SkippedTokens(toks) => toks.as_slice(),
            _ => &[],
        }
    }

    /// Reconstructs the exact source text of this trivia item.
    pub fn to_text(&self) -> String {
        match &self.data {
            TriviaData::RawText(s) => s.as_ref().to_owned(),
            TriviaData::SkippedTokens(toks) => {
                let mut out = String::new();
                for t in toks {
                    out.push_str(&t.to_full_string());
                }
                out
            }
            TriviaData::Syntax(node) => {
                let mut printer = crate::syntax::SyntaxPrinter::new();
                node.print(&mut printer);
                printer.into_string()
            }
        }
    }
}

/// Zero-allocation static or O(1)-cloneable shared slice of Trivia.
#[derive(Debug, Clone)]
pub enum TriviaList {
    Static(&'static [Trivia]),
    Shared(Arc<[Trivia]>),
}

impl Default for TriviaList {
    #[inline]
    fn default() -> Self {
        Self::Static(&TRIVIA_EMPTY)
    }
}

impl TriviaList {
    #[inline]
    pub const fn empty() -> Self {
        Self::Static(&TRIVIA_EMPTY)
    }

    #[inline]
    pub fn as_slice(&self) -> &[Trivia] {
        match self {
            Self::Static(s) => s,
            Self::Shared(s) => s.as_ref(),
        }
    }

    #[inline]
    fn match_spaces(t: &Trivia) -> Option<usize> {
        if t.kind == TriviaKind::Whitespace && t.explicit_location.is_none() {
            if let TriviaData::RawText(Cow::Borrowed(s)) = &t.data {
                let len = s.len();
                if len >= 1 && len <= 16 && s.as_bytes()[0] == b' ' {
                    return Some(len);
                }
            }
        }
        None
    }

    #[inline]
    fn is_plain_lf(t: &Trivia) -> bool {
        t.kind == TriviaKind::EndOfLine
            && t.explicit_location.is_none()
            && matches!(&t.data, TriviaData::RawText(Cow::Borrowed("\n")))
    }

    /// Converts a scratch `Vec<Trivia>` into a `TriviaList`, reusing `'static` tables
    /// for all common whitespace/newline patterns and clearing the scratch buffer.
    #[inline]
    pub fn from_scratch_vec(buf: &mut Vec<Trivia>) -> Self {
        let len = buf.len();
        if len == 0 {
            return Self::Static(&TRIVIA_EMPTY);
        }
        if len == 1 {
            let t0 = &buf[0];
            if let Some(n) = Self::match_spaces(t0) {
                buf.clear();
                return Self::Static(&TRIVIA_SPACES[n - 1]);
            }
            if t0.explicit_location.is_none() {
                if let TriviaData::RawText(Cow::Borrowed(s)) = &t0.data {
                    match (t0.kind, *s) {
                        (TriviaKind::EndOfLine, "\n") => {
                            buf.clear();
                            return Self::Static(&TRIVIA_LF);
                        }
                        (TriviaKind::EndOfLine, "\r\n") => {
                            buf.clear();
                            return Self::Static(&TRIVIA_CRLF);
                        }
                        (TriviaKind::EndOfLine, "\r") => {
                            buf.clear();
                            return Self::Static(&TRIVIA_CR);
                        }
                        (TriviaKind::Whitespace, "\t") => {
                            buf.clear();
                            return Self::Static(&TRIVIA_TAB);
                        }
                        _ => {}
                    }
                }
            }
        } else if len == 2 && Self::is_plain_lf(&buf[0]) {
            if let Some(n) = Self::match_spaces(&buf[1]) {
                buf.clear();
                return Self::Static(&TRIVIA_LF_SPACES[n - 1]);
            }
        }
        let arc: Arc<[Trivia]> = buf.drain(..).collect();
        Self::Shared(arc)
    }

    #[inline]
    pub fn from_vec(mut v: Vec<Trivia>) -> Self {
        Self::from_scratch_vec(&mut v)
    }
}

impl Deref for TriviaList {
    type Target = [Trivia];
    #[inline]
    fn deref(&self) -> &[Trivia] {
        self.as_slice()
    }
}

impl From<Vec<Trivia>> for TriviaList {
    #[inline]
    fn from(v: Vec<Trivia>) -> Self {
        Self::from_vec(v)
    }
}

/// A lexical token in the SystemVerilog Concrete Syntax Tree.
#[derive(Debug, Clone)]
pub struct Token {
    pub kind: TokenKind,
    pub raw_text: TokenStr,
    pub location: SourceLocation,
    pub trivia: TriviaList,
    pub is_missing: bool,
    pub value: TokenValue,
    pub numeric_flags: NumericTokenFlags,
}

impl Default for Token {
    fn default() -> Self {
        Self::empty()
    }
}

impl Token {
    /// Creates an empty / invalid token (used for optional/absent token slots).
    #[inline]
    pub fn empty() -> Self {
        Self {
            kind: TokenKind::Unknown,
            raw_text: TokenStr::Static(""),
            location: SourceLocation::NO_LOCATION,
            trivia: TriviaList::empty(),
            is_missing: false,
            value: TokenValue::None,
            numeric_flags: NumericTokenFlags::default(),
        }
    }

    #[inline]
    pub fn new(
        kind: TokenKind,
        raw_text: impl Into<TokenStr>,
        location: SourceLocation,
        trivia: impl Into<TriviaList>,
    ) -> Self {
        Self {
            kind,
            raw_text: raw_text.into(),
            location,
            trivia: trivia.into(),
            is_missing: false,
            value: TokenValue::None,
            numeric_flags: NumericTokenFlags::default(),
        }
    }

    pub fn new_missing(kind: TokenKind, location: SourceLocation) -> Self {
        Self {
            kind,
            raw_text: TokenStr::Static(""),
            location,
            trivia: TriviaList::empty(),
            is_missing: true,
            value: TokenValue::None,
            numeric_flags: NumericTokenFlags::default(),
        }
    }

    #[inline]
    pub fn with_value(mut self, value: TokenValue) -> Self {
        self.value = value;
        self
    }

    #[inline]
    pub fn with_numeric_flags(mut self, flags: NumericTokenFlags) -> Self {
        self.numeric_flags = flags;
        self
    }

    #[inline]
    pub fn with_trivia(mut self, trivia: impl Into<TriviaList>) -> Self {
        self.trivia = trivia.into();
        self
    }

    #[inline]
    pub fn set_trivia(&mut self, trivia: impl Into<TriviaList>) {
        self.trivia = trivia.into();
    }

    #[inline]
    pub fn with_location(mut self, location: SourceLocation) -> Self {
        self.location = location;
        self
    }

    #[inline]
    pub fn with_kind(mut self, kind: TokenKind) -> Self {
        self.kind = kind;
        self
    }

    #[inline]
    pub fn is_valid(&self) -> bool {
        self.kind != TokenKind::Unknown || !self.raw_text.is_empty() || !self.trivia.is_empty()
    }

    #[inline]
    pub fn is_empty(&self) -> bool {
        self.kind == TokenKind::Unknown && self.raw_text.is_empty() && self.trivia.is_empty()
    }

    #[inline]
    pub fn is_missing(&self) -> bool {
        self.is_missing
    }

    #[inline]
    pub fn raw_text(&self) -> &str {
        self.raw_text.as_str()
    }

    pub fn value_text(&self) -> &str {
        match &self.value {
            TokenValue::Text(s) => s.as_str(),
            _ => self.raw_text.as_str(),
        }
    }

    pub fn int_value(&self) -> Option<&SVInt> {
        match &self.value {
            TokenValue::Int(v) => Some(v),
            _ => None,
        }
    }

    pub fn real_value(&self) -> Option<f64> {
        match &self.value {
            TokenValue::Real(v) | TokenValue::Time(v, _) => Some(*v),
            _ => None,
        }
    }

    pub fn bit_value(&self) -> Option<Logic> {
        match &self.value {
            TokenValue::Bit(b) => Some(*b),
            _ => None,
        }
    }

    pub fn directive_kind(&self) -> SyntaxKind {
        match &self.value {
            TokenValue::Directive(k) => *k,
            _ => SyntaxKind::Unknown,
        }
    }

    #[inline]
    pub fn location(&self) -> SourceLocation {
        self.location
    }

    #[inline]
    pub fn range(&self) -> SourceRange {
        SourceRange::new(self.location, self.location.add(self.raw_text.len()))
    }

    #[inline]
    pub fn trivia(&self) -> &[Trivia] {
        self.trivia.as_slice()
    }

    pub fn is_on_same_line(&self) -> bool {
        !self.trivia.iter().any(|t| t.kind == TriviaKind::EndOfLine)
    }

    /// Reconstructs this token including all leading trivia.
    pub fn to_full_string(&self) -> String {
        let mut out = String::with_capacity(self.raw_text.len() + self.trivia.len() * 4);
        for t in self.trivia.as_slice() {
            out.push_str(&t.to_text());
        }
        if !self.is_missing {
            out.push_str(&self.raw_text);
        }
        out
    }
}
