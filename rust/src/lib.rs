//! Pure-Rust VFE (VeloSim Frontend) SystemVerilog parsing & UHDM elaboration frontend.
//!
//! Modules:
//! - [`text`]: Source locations, buffers, include path resolution, line tables, JSON writer.
//! - [`numeric`]: 4-state `SVInt`, `Logic`, `TimeScale`, `TimeUnit`.
//! - [`diagnostics`]: Complete `DiagCode` catalog, `Diagnostics`, and `DiagnosticEngine`.
//! - [`parsing`]: `Lexer`, `NumberParser`, `Preprocessor`, and recursive-descent `Parser`.
//! - [`syntax`]: Lossless Concrete Syntax Tree (`SyntaxNode`, 391 typed syntax structs),
//!   `SyntaxTree`, `SyntaxPrinter`, and `CSTSerializer` (`--cst-json`).

pub mod diagnostics;
pub mod numeric;
pub mod parsing;
pub mod syntax;
pub mod text;
pub mod uhdm;

pub use diagnostics::{DiagCode, Diagnostic, DiagnosticEngine, DiagnosticSeverity, Diagnostics};
pub use parsing::{LanguageVersion, Lexer, LexerOptions, Parser, ParserOptions, Preprocessor, PreprocessorOptions, Token, TokenKind, Trivia, TriviaKind};
pub use syntax::{CSTJsonMode, CSTSerializer, ParseOptions, SyntaxKind, SyntaxNode, SyntaxNodeLike, SyntaxPrinter, SyntaxTree};
pub use text::{BufferID, SourceBuffer, SourceLocation, SourceManager, SourceRange};
pub use uhdm::{ElaborationOptions, UhdmDatabase, UhdmElaborator, UhdmNode, UhdmNodeId, UhdmObjectType};
