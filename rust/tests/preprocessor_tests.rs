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

#[test]
fn test_ieee1800_22_5_1_macro_and_directive_compliance() {
    // 1. Token-level checks for exact upstream IEEE 1800 §22.5.1 patterns
    let token_src = r#"
`define FOO(x) x
`FOO(`FOO(3))

`define TOP(a, b) a + b
`TOP(`TOP(b, 1), `TOP(42, a))

`define IGN(a) foo
`IGN(`BAZ)

`define REPEAT(n, d) `REPEAT_``n(d)
`define REPEAT_0(d)
`define REPEAT_1(d) d
`define REPEAT_2(d) `REPEAT_1(d) d
`define REPEAT_3(d) `REPEAT_2(d) d
`define REPEAT_4(d) `REPEAT_3(d) d
`define FUNC(n) n
`REPEAT(`FUNC(4), "hello")

`define BAR 1
`define FROB(asdf) `asdf
`FROB(BAR)

`define MAKE(asdf) `asdf STUFF 99
`MAKE(define)
`STUFF

`define DEFIF_DEFNOT(d, a) \
    `undef d \
    `ifndef a \
        `DEFINEIT(`define d 7) \
    `endif
`define DEFINEIT(d) d \

`DEFIF_DEFNOT(GEN_M, UNDEF_M)
`GEN_M

`define COND_M \
    `ifdef GEN_M \
        32 \
    `else \
        63 \
    `endif \

`COND_M

`ifdef UNDEF_BRANCH
`define Q `endif
bogus1
`endif
`ifdef UNDEF_BRANCH
`define Q2(a) a \
  `endif \
  `else
bogus2
`else
ok1
`endif

`define CMNT_CONT bar // comment \
asdf
`CMNT_CONT
"#;
    let (toks, diags) = preprocess_tokens(token_src);
    assert!(diags.is_empty(), "diags: {diags:?}");
    let joined = toks.join(" ");
    assert!(joined.contains("3 b + 1 + 42 + a foo"), "got: {joined}");
    assert!(
        joined.contains(r#""hello" "hello" "hello" "hello""#),
        "got: {joined}"
    );
    assert!(joined.contains("1 99 7 32 ok1 bar asdf"), "got: {joined}");
    assert!(!joined.contains("bogus"), "got: {joined}");

    // 2. Full SyntaxTree parse + exact lossless to_source_string() roundtrip
    let sv_src = r#"`define FOO(x) x
`define TOP(a, b) a + b
`define IGN(a) 5
`define REPEAT(n, d) `REPEAT_``n(d)
`define REPEAT_1(d) d
`define REPEAT_2(d) `REPEAT_1(d) + d
`define REPEAT_3(d) `REPEAT_2(d) + d
`define REPEAT_4(d) `REPEAT_3(d) + d
`define FUNC(n) n
`define VAL 11
`define FROB(asdf) `asdf
`define MAKE(asdf) `asdf STUFF 99
`define DEFIF_DEFNOT(d, a) \
    `undef d \
    `ifndef a \
        `DEFINEIT(`define d 7) \
    `endif
`define DEFINEIT(d) d \

`define COND_M \
    `ifdef GEN_M \
        32 \
    `else \
        63 \
    `endif \

`define CMNT_CONT 10 + // comment \
20
module m;
  int a = `FOO(`FOO(3));
  int b = `TOP(`TOP(1, 2), `TOP(42, a));
  int c = `IGN(`BAZ);
  int r = `REPEAT(`FUNC(4), 1);
  int d = `FROB(VAL);
  `MAKE(define)
  int e = `STUFF;
  `DEFIF_DEFNOT(GEN_M, UNDEF_M)
  int f = `GEN_M;
  int g = `COND_M;
`ifdef UNDEF_BRANCH
`define Q `endif
  int bogus1;
`else
  int ok1;
`endif
  int h = `CMNT_CONT;
endmodule
"#;
    let tree = SyntaxTree::from_text_with_options(
        sv_src,
        "ieee1800_22_5_1.sv",
        ParseOptions::with_language_version(LanguageVersion::V1800_2023),
    );
    assert!(
        tree.diagnostics().is_empty(),
        "diags: {}",
        tree.format_diagnostics()
    );
    assert_eq!(tree.to_source_string(), sv_src);
}
