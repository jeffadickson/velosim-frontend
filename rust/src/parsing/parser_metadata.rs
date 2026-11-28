//! ParserMetadata collected during parsing (default nettype, timescale, top-level declarations, EOF).

use crate::numeric::TimeScale;
use crate::parsing::token::Token;
use crate::parsing::token_kind::TokenKind;

#[derive(Debug, Clone)]
pub struct ParserMetadata {
    pub eof_token: Token,
    pub default_net_type: TokenKind,
    pub unconnected_drive: TokenKind,
    pub default_time_scale: Option<TimeScale>,
    pub has_bind_directives: bool,
    pub has_config_blocks: bool,
    pub module_names: Vec<String>,
    pub package_names: Vec<String>,
    pub class_names: Vec<String>,
}

impl Default for ParserMetadata {
    fn default() -> Self {
        Self {
            eof_token: Token::empty(),
            default_net_type: TokenKind::WireKeyword,
            unconnected_drive: TokenKind::Unknown,
            default_time_scale: None,
            has_bind_directives: false,
            has_config_blocks: false,
            module_names: Vec::new(),
            package_names: Vec::new(),
            class_names: Vec::new(),
        }
    }
}
