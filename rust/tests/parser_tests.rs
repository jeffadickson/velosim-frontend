//! Comprehensive parser unit tests covering expressions, statements, members,
//! classes, constraints, SVA, covergroups, UDPs, configs, round-tripping, and error recovery.

use slang::syntax::{CSTJsonMode, SyntaxKind, SyntaxNode, SyntaxNodeLike, SyntaxTree};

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
