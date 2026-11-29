//! SyntaxTree: high-level entry point combining SourceManager, Preprocessor, Parser,
//! Diagnostics, SyntaxPrinter, and CSTSerializer.

use std::path::Path;

use crate::diagnostics::{DiagnosticEngine, Diagnostics};
use crate::parsing::lexer::LexerOptions;
use crate::parsing::lexer_facts::LanguageVersion;
use crate::parsing::parser::{Parser, ParserOptions};
use crate::parsing::parser_metadata::ParserMetadata;
use crate::parsing::preprocessor::{Preprocessor, PreprocessorOptions};
use crate::syntax::all_syntax::SyntaxNode;
use crate::syntax::cst_serializer::{CSTJsonMode, CSTSerializer};
use crate::syntax::syntax_printer::SyntaxPrinter;
use crate::text::{JsonWriter, SourceBuffer, SourceManager};

/// Combined options for parsing a `SyntaxTree`.
#[derive(Debug, Clone)]
pub struct ParseOptions {
    pub language_version: LanguageVersion,
    pub preprocessor: PreprocessorOptions,
    pub parser: ParserOptions,
}

impl Default for ParseOptions {
    fn default() -> Self {
        Self::with_language_version(LanguageVersion::V1800_2017)
    }
}

impl ParseOptions {
    pub fn with_language_version(language_version: LanguageVersion) -> Self {
        let mut lexer_options = LexerOptions::default();
        lexer_options.language_version = language_version;
        let preprocessor = PreprocessorOptions {
            language_version,
            lexer_options,
            ..PreprocessorOptions::default()
        };
        let parser = ParserOptions {
            language_version,
            ..ParserOptions::default()
        };
        Self {
            language_version,
            preprocessor,
            parser,
        }
    }
}

/// A parsed SystemVerilog Concrete Syntax Tree together with its source manager,
/// diagnostics, and parser metadata.
#[derive(Debug)]
pub struct SyntaxTree {
    root: SyntaxNode,
    source_manager: SourceManager,
    diagnostics: Diagnostics,
    metadata: ParserMetadata,
}

impl SyntaxTree {
    /// Parses a SystemVerilog compilation unit from an in-memory string.
    pub fn from_text(text: impl Into<String>) -> Self {
        Self::from_text_with_options(text, "<source>", ParseOptions::default())
    }

    /// Parses a SystemVerilog compilation unit from an in-memory string with name and options.
    pub fn from_text_with_options(
        text: impl Into<String>,
        name: impl Into<String>,
        options: ParseOptions,
    ) -> Self {
        let mut sm = SourceManager::new();
        let buf = sm.assign_text_with_name(name, text);
        Self::from_buffer(buf, sm, options)
    }

    /// Parses a SystemVerilog file from disk.
    pub fn from_file(path: impl AsRef<Path>) -> Result<Self, std::io::Error> {
        Self::from_file_with_options(path, SourceManager::new(), ParseOptions::default())
    }

    /// Parses a SystemVerilog file from disk with a configured `SourceManager` and `ParseOptions`.
    pub fn from_file_with_options(
        path: impl AsRef<Path>,
        mut source_manager: SourceManager,
        options: ParseOptions,
    ) -> Result<Self, std::io::Error> {
        let buf = source_manager.read_source(path)?;
        Ok(Self::from_buffer(buf, source_manager, options))
    }

    /// Parses a SystemVerilog compilation unit from a preloaded `SourceBuffer`.
    pub fn from_buffer(
        buffer: SourceBuffer,
        source_manager: SourceManager,
        options: ParseOptions,
    ) -> Self {
        Self::from_buffers(&[buffer], source_manager, options)
    }

    /// Parses a single SystemVerilog compilation unit from multiple `SourceBuffer`s (`--single-unit`),
    /// sharing preprocessor macros, `timescale`, and `default_nettype` across files in order.
    pub fn from_buffers(
        buffers: &[SourceBuffer],
        mut source_manager: SourceManager,
        options: ParseOptions,
    ) -> Self {
        let mut diagnostics = Diagnostics::new();
        let (root, metadata) = {
            let mut pp = Preprocessor::new(
                &mut source_manager,
                &mut diagnostics,
                options.preprocessor.clone(),
            );
            for buf in buffers.iter().rev() {
                pp.push_source(buf.clone());
            }
            let mut parser = Parser::new(pp, options.parser.clone());
            let unit = parser.parse_compilation_unit();
            (SyntaxNode::from(unit), parser.meta)
        };
        Self {
            root,
            source_manager,
            diagnostics,
            metadata,
        }
    }

    /// Parses a single SystemVerilog expression from a string.
    pub fn parse_expression(text: impl Into<String>) -> Self {
        let mut source_manager = SourceManager::new();
        let buffer = source_manager.assign_text(text);
        let mut diagnostics = Diagnostics::new();
        let (root, metadata) = {
            let mut pp = Preprocessor::new(
                &mut source_manager,
                &mut diagnostics,
                PreprocessorOptions::default(),
            );
            pp.push_source(buffer);
            let mut parser = Parser::new(pp, ParserOptions::default());
            let expr = parser.parse_expression();
            (expr, parser.meta)
        };
        Self {
            root,
            source_manager,
            diagnostics,
            metadata,
        }
    }

    /// Parses a single SystemVerilog statement from a string.
    pub fn parse_statement(text: impl Into<String>) -> Self {
        let mut source_manager = SourceManager::new();
        let buffer = source_manager.assign_text(text);
        let mut diagnostics = Diagnostics::new();
        let (root, metadata) = {
            let mut pp = Preprocessor::new(
                &mut source_manager,
                &mut diagnostics,
                PreprocessorOptions::default(),
            );
            pp.push_source(buffer);
            let mut parser = Parser::new(pp, ParserOptions::default());
            let stmt = parser.parse_statement();
            (stmt, parser.meta)
        };
        Self {
            root,
            source_manager,
            diagnostics,
            metadata,
        }
    }

    pub fn root(&self) -> &SyntaxNode {
        &self.root
    }

    pub fn diagnostics(&self) -> &Diagnostics {
        &self.diagnostics
    }

    pub fn source_manager(&self) -> &SourceManager {
        &self.source_manager
    }

    pub fn metadata(&self) -> &ParserMetadata {
        &self.metadata
    }

    pub fn format_diagnostics(&self) -> String {
        let engine = DiagnosticEngine::new(&self.source_manager);
        engine.report_all(&self.diagnostics)
    }

    /// Reconstructs the lossless source text of the parsed CST.
    pub fn to_source_string(&self) -> String {
        SyntaxPrinter::print_node_with_source(&self.root, &self.source_manager)
    }

    /// Serializes the CST to JSON matching `slang --cst-json`.
    pub fn to_cst_json(&self, mode: CSTJsonMode, pretty: bool) -> String {
        let mult = if mode == CSTJsonMode::Full { 28 } else { 8 };
        let cap = (self.source_manager.total_source_len() * mult)
            .clamp(4096, 64 * 1024 * 1024);
        let mut writer = JsonWriter::with_capacity(cap);
        writer.set_pretty_print(pretty);
        let mut serializer = CSTSerializer::new(&mut writer, mode);
        serializer.serialize_tree(&self.root, Some(&self.source_manager));
        writer.into_string()
    }
}
