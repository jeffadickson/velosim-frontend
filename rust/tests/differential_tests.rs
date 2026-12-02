//! Differential test suite comparing pure-Rust vfe-rs CST JSON output directly
//! against upstream C++ `slang --parse-only --cst-json`!

use std::io::Write;
use std::path::Path;
use std::process::{Command, Stdio};

use vfe::syntax::{CSTJsonMode, SyntaxTree};

fn upstream_slang_bin() -> String {
    std::env::var("SLANG_UPSTREAM_BIN")
        .unwrap_or_else(|_| "/home/antigravity/upstream-slang/build/bin/slang".to_string())
}

fn run_upstream_cst_json(oracle: &str, src: &str, mode: &str) -> String {
    let mut child = Command::new(oracle)
        .args(["--parse-only", "--cst-json", "-", "--cst-json-mode", mode, "-"])
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .expect("failed to spawn upstream C++ slang binary");

    child
        .stdin
        .as_mut()
        .unwrap()
        .write_all(src.as_bytes())
        .unwrap();

    let output = child.wait_with_output().unwrap();
    assert!(
        output.status.success(),
        "upstream slang failed on input:\n{src}\nstderr: {}",
        String::from_utf8_lossy(&output.stderr)
    );

    let full = String::from_utf8(output.stdout).unwrap();
    let py_bin = if cfg!(windows) { "python" } else { "python3" };
    // Normalize using python json.dumps(obj["syntaxTrees"][0], indent=2)
    let mut py = Command::new(py_bin)
        .args([
            "-c",
            "import sys, json; print(json.dumps(json.load(sys.stdin)['syntaxTrees'][0], indent=2))",
        ])
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .unwrap();
    py.stdin.as_mut().unwrap().write_all(full.as_bytes()).unwrap();
    let py_out = py.wait_with_output().unwrap();
    assert!(py_out.status.success());
    String::from_utf8(py_out.stdout).unwrap()
}

fn run_rust_cst_json(src: &str, mode: CSTJsonMode) -> String {
    let tree = SyntaxTree::from_text(src);
    assert!(
        tree.diagnostics().is_empty(),
        "vfe-rs diagnostics on input:\n{src}\n{}",
        tree.format_diagnostics()
    );
    assert_eq!(tree.to_source_string(), src, "lossless roundtrip failed");
    let raw = tree.to_cst_json(mode, false);
    let py_bin = if cfg!(windows) { "python" } else { "python3" };
    let mut py = Command::new(py_bin)
        .args(["-c", "import sys, json; print(json.dumps(json.load(sys.stdin), indent=2))"])
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .unwrap();
    py.stdin.as_mut().unwrap().write_all(raw.as_bytes()).unwrap();
    let py_out = py.wait_with_output().unwrap();
    assert!(py_out.status.success());
    String::from_utf8(py_out.stdout).unwrap()
}

fn assert_cst_parity(name: &str, src: &str) {
    let rust = run_rust_cst_json(src, CSTJsonMode::Full);
    let oracle = upstream_slang_bin();
    if !Path::new(&oracle).exists() {
        eprintln!("skipping oracle diff for {name}: {oracle} not found (set SLANG_UPSTREAM_BIN)");
        return;
    }
    let cpp = run_upstream_cst_json(&oracle, src, "full");
    if cpp != rust {
        // Produce a clean line-by-line diff preview
        let cpp_lines: Vec<&str> = cpp.lines().collect();
        let rust_lines: Vec<&str> = rust.lines().collect();
        let mut first_diff = String::new();
        for i in 0..cpp_lines.len().max(rust_lines.len()) {
            let cl = cpp_lines.get(i).copied().unwrap_or("<EOF>");
            let rl = rust_lines.get(i).copied().unwrap_or("<EOF>");
            if cl != rl {
                first_diff = format!(
                    "first diff at line {}:\n  C++ : {cl}\n  Rust: {rl}",
                    i + 1
                );
                break;
            }
        }
        panic!(
            "CST JSON mismatch for test '{name}'!\n{first_diff}\n\n--- C++ ---\n{cpp}\n--- Rust ---\n{rust}"
        );
    }
}

#[test]
fn diff_simple_module_ansi_ports() {
    assert_cst_parity(
        "simple_module_ansi_ports",
        "module top(input logic a, output logic [7:0] b);\n  assign b = {8{a}};\nendmodule\n",
    );
}

#[test]
fn diff_parameterized_module_and_instantiation() {
    assert_cst_parity(
        "parameterized_module",
        r#"module adder #(parameter int W = 8) (
  input  logic [W-1:0] a,
  input  logic [W-1:0] b,
  output logic [W-1:0] sum
);
  assign sum = a + b;
endmodule

module top;
  logic [15:0] x, y, z;
  adder #(.W(16)) u0 (.a(x), .b(y), .sum(z));
endmodule
"#,
    );
}

#[test]
fn diff_non_ansi_module() {
    assert_cst_parity(
        "non_ansi_module",
        r#"module legacy(clk, d, q);
  input clk;
  input [3:0] d;
  output reg [3:0] q;
  always @(posedge clk) q <= d;
endmodule
"#,
    );
}

#[test]
fn diff_expressions_precedence_and_casts() {
    assert_cst_parity(
        "expressions",
        r#"module exprs;
  logic [7:0] a, b, c;
  assign a = b + c * 8'hFF - (b << 2);
  assign b = (a == 8'd0) ? ~c : (c & 8'b1010_0101);
  assign c = int'(a) + signed'(b);
endmodule
"#,
    );
}

#[test]
fn diff_procedural_blocks_and_control_flow() {
    assert_cst_parity(
        "procedural_control_flow",
        r#"module fsm(input logic clk, input logic rst, input logic go, output logic [1:0] st);
  always_ff @(posedge clk or posedge rst) begin
    if (rst) begin
      st <= 2'd0;
    end else begin
      case (st)
        2'd0: if (go) st <= 2'd1;
        2'd1: st <= 2'd2;
        default: st <= 2'd0;
      endcase
    end
  end
endmodule
"#,
    );
}

#[test]
fn diff_loops_and_functions() {
    assert_cst_parity(
        "loops_and_functions",
        r#"module funcs;
  function automatic int popcount(input logic [7:0] v);
    int cnt;
    cnt = 0;
    for (int i = 0; i < 8; i++) begin
      if (v[i]) cnt += 1;
    end
    return cnt;
  endfunction
endmodule
"#,
    );
}

#[test]
fn diff_package_typedef_struct_enum() {
    assert_cst_parity(
        "package_types",
        r#"package types_pkg;
  typedef enum logic [1:0] {
    S_IDLE = 2'd0,
    S_BUSY = 2'd1
  } state_t;

  typedef struct packed {
    logic valid;
    logic [7:0] data;
  } frame_t;
endpackage : types_pkg
"#,
    );
}

#[test]
fn diff_class_inheritance_and_constraints() {
    assert_cst_parity(
        "class_and_constraints",
        r#"class packet;
  rand bit [7:0] addr;
  rand bit [7:0] data;
  constraint c_addr {
    addr inside {[8'h10:8'hFF]};
  }
  function new();
    addr = 0;
  endfunction
endclass
"#,
    );
}

#[test]
fn diff_generate_for_and_if() {
    assert_cst_parity(
        "generate_for_if",
        r#"module gen_ex #(parameter int N = 4) (input logic [N-1:0] a, output logic [N-1:0] y);
  genvar i;
  generate
    for (i = 0; i < N; i = i + 1) begin : g_bit
      if (i == 0) begin : g_zero
        assign y[i] = ~a[i];
      end else begin : g_other
        assign y[i] = a[i];
      end
    end
  endgenerate
endmodule
"#,
    );
}

#[test]
fn diff_interface_and_modport() {
    assert_cst_parity(
        "interface_modport",
        r#"interface simple_if(input logic clk);
  logic req;
  logic gnt;
  modport master (output req, input gnt);
  modport slave  (input req, output gnt);
endinterface
"#,
    );
}

#[test]
fn diff_preprocessor_define_ifdef_and_comments() {
    assert_cst_parity(
        "preprocessor_directives",
        r#"// Header comment
`timescale 1ns/1ps
`define WIDTH 8
`ifdef WIDTH
module pp_mod(input logic [`WIDTH-1:0] a, output logic [`WIDTH-1:0] b);
  /* assign output */
  assign b = a;
endmodule
`endif
"#,
    );
}

#[test]
fn diff_sva_property_and_assertion() {
    assert_cst_parity(
        "sva_property",
        r#"module sva_ex(input logic clk, input logic a, input logic b);
  property p_ab;
    @(posedge clk) a |-> ##1 b;
  endproperty
  a_ab: assert property (p_ab);
endmodule
"#,
    );
}

#[test]
fn diff_sync_fifo_rtl() {
    assert_cst_parity(
        "sync_fifo_rtl",
        r#"module sync_fifo #(
  parameter int DEPTH = 16,
  parameter int WIDTH = 32
) (
  input  logic             clk,
  input  logic             rst_n,
  input  logic             wr_en,
  input  logic             rd_en,
  input  logic [WIDTH-1:0] din,
  output logic [WIDTH-1:0] dout,
  output logic             full,
  output logic             empty
);
  localparam int PTR_W = $clog2(DEPTH);
  logic [WIDTH-1:0] mem [0:DEPTH-1];
  logic [PTR_W:0] wr_ptr, rd_ptr;

  assign empty = (wr_ptr == rd_ptr);
  assign full  = (wr_ptr[PTR_W] != rd_ptr[PTR_W]) &&
                 (wr_ptr[PTR_W-1:0] == rd_ptr[PTR_W-1:0]);
  assign dout  = mem[rd_ptr[PTR_W-1:0]];

  always_ff @(posedge clk or negedge rst_n) begin
    if (!rst_n) begin
      wr_ptr <= '0;
      rd_ptr <= '0;
    end else begin
      if (wr_en && !full) begin
        mem[wr_ptr[PTR_W-1:0]] <= din;
        wr_ptr <= wr_ptr + 1'b1;
      end
      if (rd_en && !empty) begin
        rd_ptr <= rd_ptr + 1'b1;
      end
    end
  end
endmodule
"#,
    );
}

#[test]
fn diff_streaming_and_assignment_patterns() {
    assert_cst_parity(
        "streaming_and_patterns",
        r#"module stream_pat;
  logic [31:0] x, y;
  int arr [4];
  initial begin
    y = {<< 8 {x}};
    arr = '{0, 1, 2, 3};
    arr = '{default: 0};
    arr = '{4{1}};
  end
endmodule
"#,
    );
}

#[test]
fn diff_case_inside_and_foreach_and_fork() {
    assert_cst_parity(
        "case_inside_foreach_fork",
        r#"module ctrl;
  int arr [4];
  int x;
  initial begin
    foreach (arr[i]) begin
      case (arr[i]) inside
        [0:3]: x = 1;
        4, 5:  x = 2;
        default: x = 0;
      endcase
    end
    do begin
      x = x - 1;
    end while (x > 0);
    fork
      #5 x = 1;
      #10 x = 2;
    join_any
  end
endmodule
"#,
    );
}

#[test]
fn diff_attributes_and_gate_primitives() {
    assert_cst_parity(
        "attributes_and_gates",
        r#"(* keep = "true" *) module gate_ex(input wire a, input wire b, output wire y);
  (* dont_touch *) wire w;
  and #(1, 2) u1 (w, a, b);
  not u2 (y, w);
endmodule
"#,
    );
}

#[test]
fn diff_dpi_and_let_and_alias() {
    assert_cst_parity(
        "dpi_let_alias",
        r#"module misc;
  wire a, b;
  alias a = b;
  let max(x, y) = (x > y) ? x : y;
  import "DPI-C" pure function int c_mul(input int a, input int b);
  export "DPI-C" function sv_cb;
  function int sv_cb(int v);
    return v + 1;
  endfunction
endmodule
"#,
    );
}

#[test]
fn diff_covergroup_and_clocking() {
    assert_cst_parity(
        "covergroup_clocking",
        r#"module cov_clk(input logic clk, input logic [3:0] a, input logic b);
  clocking cb @(posedge clk);
    default input #1ns output #2ns;
    input a;
    output b;
  endclocking

  covergroup cg @(posedge clk);
    cp_a: coverpoint a {
      bins lo = {[0:7]};
      bins hi = {[8:15]};
    }
    cx: cross cp_a, b;
  endgroup
endmodule
"#,
    );
}

#[test]
fn diff_udp_and_config_and_specify() {
    assert_cst_parity(
        "udp_config_specify",
        r#"module spec_m(input logic a, output logic y);
  specify
    (a => y) = (1, 2);
  endspecify
endmodule

primitive udp_inv(y, a);
  output y;
  input a;
  table
    0 : 1;
    1 : 0;
  endtable
endprimitive

config cfg_m;
  design work.spec_m;
  default liblist work;
endconfig
"#,
    );
}

#[test]
fn diff_function_like_macros() {
    assert_cst_parity(
        "function_like_macros",
        r#"`define ADD(a, b) ((a) + (b))
module mac_ex;
  int x = `ADD(1, 2);
endmodule
"#,
    );
}

