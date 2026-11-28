//! Diagnostic data structures, collection, and human-readable formatting engine.

use std::collections::HashMap;
use std::fmt;

use crate::diagnostics::diag_code::{DiagCode, DiagnosticSeverity};
use crate::text::{SourceLocation, SourceManager, SourceRange};

/// An argument attached to a diagnostic message.
#[derive(Debug, Clone, PartialEq)]
pub enum DiagArg {
    Str(String),
    Int(i64),
    UInt(u64),
    Char(char),
}

impl fmt::Display for DiagArg {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            DiagArg::Str(s) => f.write_str(s),
            DiagArg::Int(i) => write!(f, "{i}"),
            DiagArg::UInt(u) => write!(f, "{u}"),
            DiagArg::Char(c) => write!(f, "{c}"),
        }
    }
}

impl From<String> for DiagArg {
    fn from(s: String) -> Self {
        DiagArg::Str(s)
    }
}

impl From<&str> for DiagArg {
    fn from(s: &str) -> Self {
        DiagArg::Str(s.to_string())
    }
}

impl From<i64> for DiagArg {
    fn from(v: i64) -> Self {
        DiagArg::Int(v)
    }
}

impl From<usize> for DiagArg {
    fn from(v: usize) -> Self {
        DiagArg::UInt(v as u64)
    }
}

impl From<u64> for DiagArg {
    fn from(v: u64) -> Self {
        DiagArg::UInt(v)
    }
}

impl From<u32> for DiagArg {
    fn from(v: u32) -> Self {
        DiagArg::UInt(v as u64)
    }
}

impl From<char> for DiagArg {
    fn from(c: char) -> Self {
        DiagArg::Char(c)
    }
}

/// A single compiler diagnostic with code, location, arguments, highlight ranges, and notes.
#[derive(Debug, Clone)]
pub struct Diagnostic {
    pub code: DiagCode,
    pub location: SourceLocation,
    pub args: Vec<DiagArg>,
    pub ranges: Vec<SourceRange>,
    pub notes: Vec<Diagnostic>,
}

impl Diagnostic {
    pub fn new(code: DiagCode, location: SourceLocation) -> Self {
        Self {
            code,
            location,
            args: Vec::new(),
            ranges: Vec::new(),
            notes: Vec::new(),
        }
    }

    pub fn arg(mut self, value: impl Into<DiagArg>) -> Self {
        self.args.push(value.into());
        self
    }

    pub fn range(mut self, range: SourceRange) -> Self {
        self.ranges.push(range);
        self
    }

    pub fn add_note(&mut self, code: DiagCode, location: SourceLocation) -> &mut Diagnostic {
        self.notes.push(Diagnostic::new(code, location));
        self.notes.last_mut().unwrap()
    }

    pub fn is_error(&self) -> bool {
        matches!(
            self.code.default_severity(),
            DiagnosticSeverity::Error | DiagnosticSeverity::Fatal
        )
    }

    /// Formats the diagnostic message by substituting `{}` and `{N}` placeholders.
    pub fn format_message(&self) -> String {
        let fmt_str = self.code.format_str();
        let mut out = String::with_capacity(fmt_str.len() + 16);
        let bytes = fmt_str.as_bytes();
        let mut i = 0;
        let mut next_arg = 0usize;
        while i < bytes.len() {
            if bytes[i] == b'{' {
                if i + 1 < bytes.len() && bytes[i + 1] == b'{' {
                    out.push('{');
                    i += 2;
                    continue;
                }
                if let Some(close) = fmt_str[i..].find('}') {
                    let inner = &fmt_str[i + 1..i + close];
                    let idx = if inner.is_empty() {
                        let c = next_arg;
                        next_arg += 1;
                        Some(c)
                    } else {
                        inner.split(':').next().and_then(|s| s.parse::<usize>().ok())
                    };
                    if let Some(arg) = idx.and_then(|k| self.args.get(k)) {
                        out.push_str(&arg.to_string());
                    } else {
                        out.push_str(&fmt_str[i..=i + close]);
                    }
                    i += close + 1;
                    continue;
                }
            } else if bytes[i] == b'}' && i + 1 < bytes.len() && bytes[i + 1] == b'}' {
                out.push('}');
                i += 2;
                continue;
            }
            let ch = fmt_str[i..].chars().next().unwrap();
            out.push(ch);
            i += ch.len_utf8();
        }
        out
    }
}

/// A collection of diagnostics accumulated during lexing, preprocessing, and parsing.
#[derive(Debug, Clone, Default)]
pub struct Diagnostics {
    items: Vec<Diagnostic>,
}

impl Diagnostics {
    pub fn new() -> Self {
        Self { items: Vec::new() }
    }

    pub fn add(&mut self, code: DiagCode, location: SourceLocation) -> &mut Diagnostic {
        self.items.push(Diagnostic::new(code, location));
        self.items.last_mut().unwrap()
    }

    pub fn add_range(&mut self, code: DiagCode, range: SourceRange) -> &mut Diagnostic {
        let mut d = Diagnostic::new(code, range.start);
        d.ranges.push(range);
        self.items.push(d);
        self.items.last_mut().unwrap()
    }

    pub fn push(&mut self, diag: Diagnostic) {
        self.items.push(diag);
    }

    pub fn extend(&mut self, other: Diagnostics) {
        self.items.extend(other.items);
    }

    pub fn is_empty(&self) -> bool {
        self.items.is_empty()
    }

    pub fn len(&self) -> usize {
        self.items.len()
    }

    pub fn iter(&self) -> std::slice::Iter<'_, Diagnostic> {
        self.items.iter()
    }

    pub fn as_slice(&self) -> &[Diagnostic] {
        &self.items
    }

    pub fn clear(&mut self) {
        self.items.clear();
    }

    pub fn has_errors(&self) -> bool {
        self.items.iter().any(|d| d.is_error())
    }
}

/// Formats diagnostics with source locations, severities, and source line snippets.
#[derive(Debug, Clone)]
pub struct DiagnosticEngine<'a> {
    source_manager: &'a SourceManager,
    severities: HashMap<DiagCode, DiagnosticSeverity>,
}

impl<'a> DiagnosticEngine<'a> {
    pub fn new(source_manager: &'a SourceManager) -> Self {
        Self {
            source_manager,
            severities: HashMap::new(),
        }
    }

    pub fn set_severity(&mut self, code: DiagCode, severity: DiagnosticSeverity) {
        self.severities.insert(code, severity);
    }

    pub fn get_severity(&self, code: DiagCode) -> DiagnosticSeverity {
        self.severities
            .get(&code)
            .copied()
            .unwrap_or_else(|| code.default_severity())
    }

    pub fn report_all(&self, diags: &Diagnostics) -> String {
        let mut out = String::new();
        for d in diags.iter() {
            self.format_one(d, &mut out);
        }
        out
    }

    fn format_one(&self, diag: &Diagnostic, out: &mut String) {
        let sev = self.get_severity(diag.code);
        if sev == DiagnosticSeverity::Ignored {
            return;
        }
        use std::fmt::Write;
        if diag.location.valid() {
            let file = self.source_manager.get_file_name(diag.location);
            let line = self.source_manager.get_line_number(diag.location);
            let col = self.source_manager.get_column_number(diag.location);
            let _ = write!(out, "{file}:{line}:{col}: ");
        }
        let _ = writeln!(out, "{}: {}", sev.as_str(), diag.format_message());
        if diag.location.valid() {
            if let Some(line_text) = self.source_manager.get_line_text(diag.location) {
                let col = self.source_manager.get_column_number(diag.location);
                let _ = writeln!(out, "  {line_text}");
                if col > 0 {
                    let spaces = " ".repeat(col.saturating_sub(1));
                    let _ = writeln!(out, "  {spaces}^");
                }
            }
        }
        for note in &diag.notes {
            self.format_one(note, out);
        }
    }
}
