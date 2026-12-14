//! Comprehensive parser unit tests covering expressions, statements, members,
//! classes, constraints, SVA, covergroups, UDPs, configs, round-tripping, and error recovery.

use vfe::syntax::{CSTJsonMode, SyntaxKind, SyntaxNode, SyntaxNodeLike, SyntaxTree};

fn parse_ok(src: &str) -> SyntaxTree {
    let tree = SyntaxTree::from_text(src);
    assert!(
        tree.diagnostics().is_empty(),
        "unexpected diagnostics for:\n{src}\n---\n{}",
        tree.format_diagnostics()
    );
    assert_eq!(
        tree.to_source_string(),
        src,
        "lossless CST roundtrip mismatch!"
    );
    tree
}

#[test]
fn constraint_braces_progress() {
    parse_ok("class C; rand bit a,b; constraint c { {a,b} != 0; if(a) { {b,a} == 2; } else {a,b} != 1; } endclass");
    let bad = SyntaxTree::from_text("class C; constraint c { , ) ; } endclass");
    assert!(!bad.diagnostics().is_empty());
}

#[test]
fn test_expression_precedence_and_literals() {
    let t = SyntaxTree::parse_expression("a + b * c ** 2");
    assert!(t.diagnostics().is_empty());
    assert_eq!(t.root().kind(), SyntaxKind::AddExpression);

    let t = SyntaxTree::parse_expression("8'h1e+2");
    assert!(t.diagnostics().is_empty(), "{}", t.format_diagnostics());
    assert_eq!(t.root().kind(), SyntaxKind::AddExpression);
    if let SyntaxNode::BinaryExpression(bin) = t.root() {
        assert_eq!(bin.left.kind(), SyntaxKind::IntegerVectorExpression);
        assert_eq!(bin.right.kind(), SyntaxKind::IntegerLiteralExpression);
    } else {
        panic!("expected BinaryExpression");
    }

    let t = SyntaxTree::parse_expression("a ? b : c ? d : e");
    assert!(t.diagnostics().is_empty());
    assert_eq!(t.root().kind(), SyntaxKind::ConditionalExpression);

    let t = SyntaxTree::parse_expression("x inside {1, [2:5], [10+/-2]}");
    assert!(t.diagnostics().is_empty());
    assert_eq!(t.root().kind(), SyntaxKind::InsideExpression);

    let t = SyntaxTree::parse_expression("{<< 8 {a, b with [0+:4]}}");
    assert!(t.diagnostics().is_empty());
    assert_eq!(t.root().kind(), SyntaxKind::StreamingConcatenationExpression);

    let t = SyntaxTree::parse_expression("'{a: 1, b: 2, default: 0}");
    assert!(t.diagnostics().is_empty());
    assert_eq!(t.root().kind(), SyntaxKind::AssignmentPatternExpression);

    let t = SyntaxTree::parse_expression("int'(foo) + signed'(bar) + 8'(baz)");
    assert!(t.diagnostics().is_empty());
    assert_eq!(t.root().kind(), SyntaxKind::AddExpression);
}

#[test]
fn test_statements_all_constructs() {
    let src = r#"
module stmts;
  logic clk, rst, en;
  logic [7:0] a, b, c;
  int arr[4];
  event ev;

  always_ff @(posedge clk or negedge rst) begin : proc_blk
    if (!rst) begin
      a <= 8'h00;
    end else if (en) begin
      a <= #1 b + 8'd1;
    end else begin
      unique case (b)
        8'h00, 8'h01: c = a;
        default: c = ~a;
      endcase
    end
  end : proc_blk

  initial begin
    for (int i = 0; i < 4; i++) begin
      arr[i] = i * 2;
    end
    foreach (arr[idx]) begin
      arr[idx] += 1;
    end
    do begin
      a = a - 1;
    end while (a > 0);
    repeat (3) @(posedge clk);
    fork : f1
      #5 -> ev;
      wait (en) disable fork;
    join_none
    void'(foo(1, .bar(2)));
    assert (a == 0) else $error("fail");
  end
endmodule
"#;
    parse_ok(src);
}

#[test]
fn test_classes_packages_constraints_and_dpi() {
    let src = r#"
package my_pkg;
  typedef enum logic [1:0] { IDLE = 2'd0, RUN = 2'd1, DONE = 2'd2 } state_e;
  typedef struct packed {
    logic valid;
    logic [7:0] data;
  } pkt_t;

  import "DPI-C" pure function int c_add(input int a, input int b);

  class base_tx #(parameter int W = 8);
    rand bit [W-1:0] payload;
    protected int id;

    constraint c_range {
      soft payload inside {[1:100]};
      solve id before payload;
    }

    function new(int id = 0);
      this.id = id;
    endfunction

    virtual function int get_id();
      return id;
    endfunction

    extern virtual task run();
  endclass : base_tx

  class ext_tx extends base_tx #(16);
    function new(int id = 1);
      super.new(id);
    endfunction
  endclass
endpackage : my_pkg
"#;
    let tree = parse_ok(src);
    assert_eq!(tree.metadata().package_names, vec!["my_pkg"]);
    assert_eq!(tree.metadata().class_names, vec!["base_tx", "ext_tx"]);
}

#[test]
fn test_interfaces_modports_clocking_generates_and_instantiations() {
    let src = r#"
interface bus_if #(parameter int DW = 32) (input logic clk);
  logic valid;
  logic ready;
  logic [DW-1:0] data;

  modport master (output valid, output data, input ready);
  modport slave  (input valid, input data, output ready);

  clocking cb @(posedge clk);
    default input #1step output #2ns;
    input valid, data;
    output ready;
  endclocking
endinterface

module top #(parameter int N = 4) (
  input  logic clk,
  input  logic rst_n,
  output logic [N-1:0] done
);
  bus_if #(.DW(16)) u_bus (.clk(clk));

  genvar g;
  generate
    for (g = 0; g < N; g = g + 1) begin : gen_lane
      if (g == 0) begin : gen_first
        assign done[g] = rst_n;
      end else begin : gen_rest
        and #(1, 2) u_and (done[g], rst_n, done[g-1]);
      end
    end
  endgenerate
endmodule
"#;
    parse_ok(src);
}

#[test]
fn test_sva_assertions_covergroup_udp_specify_config() {
    let src = r#"
module sva_and_cov(input logic clk, input logic req, input logic ack, input logic [3:0] addr);
  sequence s_handshake;
    req ##[1:3] ack;
  endsequence

  property p_req_ack;
    @(posedge clk) disable iff (!req) req |-> ##1 ack;
  endproperty

  a_req_ack: assert property (p_req_ack);

  covergroup cg @(posedge clk);
    cp_addr: coverpoint addr {
      bins low = {[0:7]};
      bins high = {[8:15]};
    }
    cx: cross cp_addr, req;
  endgroup

  specify
    (req => ack) = (1, 2);
    $setup(req, posedge clk, 3);
  endspecify
endmodule

primitive my_and (y, a, b);
  output y;
  input a, b;
  table
    0 0 : 0;
    0 1 : 0;
    1 0 : 0;
    1 1 : 1;
  endtable
endprimitive

config cfg_top;
  design work.sva_and_cov;
  default liblist work;
endconfig
"#;
    let tree = parse_ok(src);
    assert!(tree.metadata().has_config_blocks);
}

#[test]
fn test_error_recovery_and_lossless_roundtrip() {
    let broken = "module m(input logic a); assign b = ; endmodule\n";
    let tree = SyntaxTree::from_text(broken);
    assert!(tree.diagnostics().has_errors());
    assert_eq!(tree.to_source_string(), broken);
    // CST JSON serialization still succeeds on trees with missing tokens
    let json = tree.to_cst_json(CSTJsonMode::Full, true);
    assert!(json.contains("\"kind\": \"ModuleDeclaration\""));
}

#[test]
fn test_malformed_function_macro_inside_actual_arg_lossless() {
    let src = "`define FZ_BIAS(( 16'd12\n`define FZ_XOR(a, b) ((a) ^ (b))\nmodule m(input logic [15:0] x, output logic [15:0] y);\n  always_comb y = `FZ_XOR(x, `FZ_BIAS);\nendmodule\n";
    let tree = SyntaxTree::from_text(src);
    assert_eq!(tree.to_source_string(), src);
    let ok = "`define M2(z) ((z)+1)\n`define M1(a) (a)\nmodule m2; wire w = `M1(`M2(x)); endmodule\n";
    assert_eq!(SyntaxTree::from_text(ok).to_source_string(), ok);
}

#[test]
fn test_ieee1800_randsequence_and_classes() {
    let src = r#"
interface class base_ic1;
  pure virtual function void f1(logic, logic[]);
endclass

interface class base_ic2;
  pure virtual function void f2(input, input int);
endclass

interface class derived_ic extends base_ic1, base_ic2;
endclass

class static my_cls;
  virtual class inner_vc;
  endclass
  interface class inner_ic;
  endclass
  rand int x;
  rand bit q;
  constraint c_imp {
    q -> { x == 1; }
  }
  extern function new();
endclass

function my_cls::new();
endfunction : new

interface if_m;
  extern task Read(input logic [7:0]);
  modport mp(import task Read(input logic [7:0]));
endinterface

module rs_and_body;
  task automatic if_m.Read(input logic [7:0] d);
  endtask

  task t_body;
    const ref int r;
    nettype logic my_nt;
  endtask

  initial begin
    int a, b;
    randsequence (main)
      main : rand join (0.5) p1 p2 := 1 | rand join p1 p2 := 2;
      p1 : if (a) p2 else p3;
      p2 : repeat (3) p3;
      p3 : case (b)
             0: p4;
             default: p4;
           endcase;
      p4 : { a = a + 1; };
    endsequence
  end
endmodule
"#;
    parse_ok(src);
}

#[test]
fn test_ieee1800_covergroup_full() {
    let src = r#"
module cov_full;
  logic [3:0] a, b;
  typedef logic [3:0] nibble_t;

  covergroup cg_blk @@(begin foo or end bar);
    ;
    typedef int my_int_t;
    function int helper(int v);
      return v + 1;
    endfunction
    int cp_a: coverpoint a {
      ;
      typedef int inner_t;
      bins low = {[0:3]};
      bins trans = (0 => 1 => [2:4] => 5[*2] => 6[->1:3] => 7[=2]);
      bins with_id = b with (item > 0);
    }
    nibble_t cp_b: coverpoint b;
    cx: cross cp_a, cp_b {
      bins c1 = binsof(cp_a) intersect {[0:3]} && !binsof(cp_b);
      bins c2 = !(binsof(cp_a) || binsof(cp_b)) with (cp_a + cp_b < 8);
    }
  endgroup
endmodule
"#;
    parse_ok(src);
}

#[test]
fn test_ieee1800_sva_events_and_expressions() {
    let src = r#"
module sva_events(input logic clk, input logic a, input logic b, input logic c);
  sequence s_plus;
    a[+] ##1 (((c))[*3]);
  endsequence

  property p_combo;
    (a and not b) or (@(posedge b) a iff b);
  endproperty

  property p_args(event ev, untyped u1, untyped u2, untyped u3);
    @(ev) a |-> b;
  endproperty

  assert property (p_args(posedge clk, default, @(posedge clk), @$global_clock));
  assert property (p_args(negedge clk, , edge a, ));

  logic [1:0] arr [0:2];
  always @((a) && (b)) begin
    if (a ? b : c) begin
      arr = type(arr)'{2'd1, 2'd2, 2'd3};
    end
    if (a matches 1'b1 ? 1 : 0) begin
      for (enum {A, B} f = A; f < B; f = f + 1) begin
      end
    end
  end
endmodule
"#;
    parse_ok(src);
}

#[test]
fn test_ieee1800_udp_specify_params_and_checkers() {
    let src = r#"
extern primitive ext_udp(output y, input a, b);

primitive ansi_udp((* keep *) output reg q = 1'b0, (* keep *) input d, clk);
  table
    0 r : ? : 0;
    1 r : ? : 1;
  endtable
endprimitive

primitive wild_udp(.*);
  (* keep *) output y;
  (* keep *) input a;
  table
    0 : 1;
    1 : 0;
  endtable
endprimitive

package pkg;
  typedef logic [7:0] data_t;
  checker chk(input logic x);
  endchecker
  class C #(parameter type T = int);
  endclass
endpackage

checker c1;
endchecker

interface I;
  typedef logic [3:0] data_t;
  logic sig;
  modport mod(input sig);
endinterface

module sub #(parameter type T = int, U = logic, int N = 4:3:9) ();
endmodule

module top #(parameter type T = pkg::C#()) (y);
  I.mod y;
  typedef y.data_t my_data_t;
  pkg::data_t [1:0] mem_d;
  sub #66 u_sub();
  sub #(pkg::C#(T), T) u_sub2();
  ansi_udp (strong0, weak1) u_udp(q, d, clk);
  pkg::chk u_chk1(clk);
  $unit::c1 u_chk2();
  defparam u_sub.N = 1:2:3;

  initial begin
    pkg::chk u_proc_chk(clk);
  end

  specify
    specparam PATHPULSE$ = (1:2:3, 4:5:6);
    pulsestyle_onevent q;
    showcancelled q;
    noshowcancelled q;
    if (en) (d +=> q) = (1, 2);
    (d -=> q) = 1, 2;
    ifnone (d => q) = 3;
    (posedge clk => (q +: d)) = (1:2:3);
    $setup(d &&& en, edge[01, x1] clk, 1:2:3);
  endspecify
endmodule

bind top pkg::chk u_bound_chk(clk);
"#;
    parse_ok(src);
}

#[test]
fn test_ieee1800_coverage_macros_and_define_include() {
    let src = r#"
module cov_macros;
  localparam int M0 = `SV_COV_START;
  localparam int M1 = `SV_COV_STOP;
  localparam int M2 = `SV_COV_RESET;
  localparam int M3 = `SV_COV_CHECK;
  localparam int M4 = `SV_COV_MODULE;
  localparam int M5 = `SV_COV_HIER;
  localparam int M6 = `SV_COV_ASSERTION;
  localparam int M7 = `SV_COV_FSM_STATE;
  localparam int M8 = `SV_COV_STATEMENT;
  localparam int M9 = `SV_COV_TOGGLE;
  localparam int M10 = `SV_COV_OVERFLOW;
  localparam int M11 = `SV_COV_ERROR;
  localparam int M12 = `SV_COV_NOCOV;
  localparam int M13 = `SV_COV_OK;
  localparam int M14 = `SV_COV_PARTIAL;
endmodule
"#;
    let tree = SyntaxTree::from_text(src);
    assert!(
        tree.diagnostics().is_empty(),
        "unexpected diagnostics:\n{}",
        tree.format_diagnostics()
    );
}

