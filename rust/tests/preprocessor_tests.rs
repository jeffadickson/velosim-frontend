//! Preprocessor unit tests ported from upstream slang PreprocessorTests.cpp.

use std::fs;
use std::time::{SystemTime, UNIX_EPOCH};

use slang::parsing::{LanguageVersion, Preprocessor, PreprocessorOptions, TokenKind};
use slang::syntax::{ParseOptions, SyntaxTree};
use slang::text::SourceManager;
use slang::{DiagCode, Diagnostics};

fn preprocess_tokens(src: &str) -> (Vec<String>, Diagnostics) {
    let mut sm = SourceManager::new();
    let buf = sm.assign_text(src);
    let mut diags = Diagnostics::new();
    let mut pp = Preprocessor::new(&mut sm, &mut diags, PreprocessorOptions::default());
    pp.push_source(buf);
    let mut out = Vec::new();
    loop {
        let tok = pp.next();
        if tok.kind == TokenKind::EndOfFile {
            break;
        }
        out.push(tok.raw_text().to_string());
    }
    (out, diags)
}

#[test]
fn test_object_and_function_macros() {
    let src = r#"
`define WIDTH 8
`define ADD(a, b = 1) ((a) + (b))
logic [`WIDTH-1:0] x = `ADD(3, 4);
logic [`WIDTH-1:0] y = `ADD(5);
"#;
    let (toks, diags) = preprocess_tokens(src);
    assert!(diags.is_empty(), "diags: {diags:?}");
    let joined = toks.join(" ");
    assert!(joined.contains("logic [ 8 - 1 : 0 ] x = ( ( 3 ) + ( 4 ) ) ;"));
    assert!(joined.contains("logic [ 8 - 1 : 0 ] y = ( ( 5 ) + ( 1 ) ) ;"));
}

#[test]
fn test_token_pasting_and_stringification() {
    let src = r#"
`define CAT(a, b) a``b
`define STR(x) `"hello x`"
int `CAT(foo_, bar) = 1;
string s = `STR(world);
"#;
    let (toks, diags) = preprocess_tokens(src);
    assert!(diags.is_empty(), "diags: {diags:?}");
    let joined = toks.join(" ");
    assert!(joined.contains("int foo_bar = 1 ;"), "got: {joined}");
    assert!(joined.contains(r#"string s = "hello world" ;"#), "got: {joined}");
}

#[test]
fn test_ifdef_elsif_else_endif_and_boolean_expr() {
    let src = r#"
`define A
`ifdef A
  int a_val;
`else
  int bad_val;
`endif

`ifndef B
  int b_missing;
`endif

`ifdef (A && !B)
  int sv2023_ok;
`elsif A
  int unreachable;
`endif
"#;
    let (toks, diags) = preprocess_tokens(src);
    assert!(diags.is_empty(), "diags: {diags:?}");
    let joined = toks.join(" ");
    assert!(joined.contains("int a_val ;"));
    assert!(!joined.contains("bad_val"));
    assert!(joined.contains("int b_missing ;"));
    assert!(joined.contains("int sv2023_ok ;"));
    assert!(!joined.contains("unreachable"));
}

#[test]
fn test_undef_and_undefineall() {
    let src = r#"
`define FOO 1
`undef FOO
`ifdef FOO
  int bad;
`else
  int good;
`endif
`define BAR 2
`undefineall
`ifdef BAR
  int bad2;
`else
  int good2;
`endif
"#;
    let (toks, diags) = preprocess_tokens(src);
    assert!(diags.is_empty(), "diags: {diags:?}");
    let joined = toks.join(" ");
    assert!(joined.contains("int good ;"));
    assert!(joined.contains("int good2 ;"));
    assert!(!joined.contains("bad"));
}

#[test]
fn test_include_files() {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_nanos();
    let dir = std::env::temp_dir().join(format!("slang_rs_inc_{stamp}"));
    fs::create_dir_all(&dir).unwrap();
    let hdr = dir.join("defs.svh");
    fs::write(&hdr, "`define MAGIC 42\nparameter int P = `MAGIC;\n").unwrap();
    let top = dir.join("top.sv");
    fs::write(&top, "module m;\n`include \"defs.svh\"\nendmodule\n").unwrap();

    let mut sm = SourceManager::new();
    sm.add_user_directories(&dir);
    let tree = SyntaxTree::from_file_with_options(&top, sm, ParseOptions::default()).unwrap();
    assert!(
        tree.diagnostics().is_empty(),
        "diags: {}",
        tree.format_diagnostics()
    );
    let json = tree.to_cst_json(slang::CSTJsonMode::Full, false);
    assert!(json.contains("IncludeDirective"));
    assert!(json.contains("\"fromExpansion\":true"));

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn test_begin_keywords_and_timescale_and_default_nettype() {
    let src = r#"
`timescale 1ns / 1ps
`default_nettype none
`begin_keywords "1364-1995"
module m;
  wire logic;
endmodule
`end_keywords
`default_nettype wire
"#;
    let tree = SyntaxTree::from_text_with_options(
        src,
        "test.sv",
        ParseOptions::with_language_version(LanguageVersion::V1800_2017),
    );
    assert!(
        tree.diagnostics().is_empty(),
        "diags: {}",
        tree.format_diagnostics()
    );
    assert!(tree.metadata().default_time_scale.is_some());
    assert_eq!(tree.metadata().default_net_type, TokenKind::WireKeyword);
}

#[test]
fn test_recursive_macro_guard() {
    let src = r#"
`define LOOP `LOOP
int x = `LOOP;
"#;
    let (_, diags) = preprocess_tokens(src);
    assert!(diags.iter().any(|d| d.code == DiagCode::RecursiveMacro));
}

#[test]
fn test_intrinsic_file_and_line_macros() {
    let src = "string f = `__FILE__;\nint l = `__LINE__;\n";
    let (toks, diags) = preprocess_tokens(src);
    assert!(diags.is_empty(), "diags: {diags:?}");
    assert!(toks.contains(&"\"<source>\"".to_string()));
    assert!(toks.contains(&"2".to_string()));
}

#[test]
fn test_define_with_include_directive_and_coverage_macros() {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_nanos();
    let dir = std::env::temp_dir().join(format!("slang_rs_def_inc_{stamp}"));
    fs::create_dir_all(&dir).unwrap();
    let hdr = dir.join("body.svh");
    fs::write(&hdr, "localparam int INC_VAL = `SV_COV_MODULE;\n").unwrap();
    let top = dir.join("top.sv");
    fs::write(
        &top,
        "`define INC_BODY `include \"body.svh\"\nmodule m;\n  `INC_BODY\nendmodule\n",
    )
    .unwrap();

    let mut sm = SourceManager::new();
    sm.add_user_directories(&dir);
    let tree = SyntaxTree::from_file_with_options(&top, sm, ParseOptions::default()).unwrap();
    assert!(
        tree.diagnostics().is_empty(),
        "diags: {}",
        tree.format_diagnostics()
    );
    let _ = fs::remove_dir_all(&dir);
}

