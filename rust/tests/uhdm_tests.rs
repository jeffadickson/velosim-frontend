use slang::syntax::SyntaxTree;
use slang::uhdm::capnp_wire::CapnpPackedStream;
use slang::uhdm::vpi::*;
use slang::uhdm::{ElaborationOptions, UhdmDatabase, UhdmElaborator, UhdmObjectType};

fn parse_ok(src: &str) -> SyntaxTree {
    let tree = SyntaxTree::from_text(src);
    assert!(
        tree.diagnostics().is_empty(),
        "unexpected diagnostics:\n{}",
        tree.format_diagnostics()
    );
    tree
}

#[test]
fn uhdm_capnp_packed_roundtrip() {
    let mut raw = vec![0u8; 64];
    raw[16] = 0x11;
    raw[19] = 0x42;
    raw[23] = 0x7f;
    for i in 24..40 {
        raw[i] = (i + 1) as u8;
    }
    let packed = CapnpPackedStream::pack(&raw);
    let unpacked = CapnpPackedStream::unpack(&packed).expect("unpack");
    assert_eq!(unpacked, raw);
}

#[test]
fn uhdm_counter_elaboration_and_roundtrip() {
    let tree = parse_ok(
        r#"module counter #(parameter int WIDTH = 8) (
    input  logic clk,
    input  logic rst_n,
    output logic [WIDTH-1:0] count
);
    always_ff @(posedge clk or negedge rst_n) begin
        if (!rst_n) count <= '0;
        else count <= count + 1'b1;
    end
endmodule
"#,
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let bytes = db.to_packed_bytes();
    assert!(bytes.len() > 64);

    let reloaded = UhdmDatabase::from_packed_bytes(&bytes).expect("reload");
    assert_eq!(reloaded.designs().len(), 1);
    let design = reloaded.node(reloaded.designs()[0]);
    assert_eq!(design.get_string(VPI_NAME), Some("design"));
    assert!(design.get_bool(VPI_ELABORATED));
    let tops = design.many(UHDM_TOP_MODULES);
    assert_eq!(tops.len(), 1);
    let m = reloaded.node(tops[0]);
    assert_eq!(m.get_string(VPI_NAME), Some("counter"));
    assert_eq!(m.get_string(VPI_DEF_NAME), Some("work@counter"));
    assert_eq!(m.many(VPI_PORT).len(), 3);
    assert_eq!(m.many(VPI_PROCESS).len(), 1);
    let proc = reloaded.node(m.many(VPI_PROCESS)[0]);
    assert_eq!(proc.get_int(VPI_ALWAYS_TYPE), Some(VPI_ALWAYS_FF as i64));
}

#[test]
fn uhdm_hierarchy_and_param_overrides() {
    let tree = parse_ok(
        r#"module adder #(parameter int W = 8) (
    input  logic [W-1:0] a,
    input  logic [W-1:0] b,
    output logic [W-1:0] sum
);
    assign sum = a + b;
endmodule

module hier_top (
    input  logic [15:0] x,
    input  logic [15:0] y,
    output logic [15:0] z
);
    adder #(.W(16)) u0 (.a(x), .b(y), .sum(z));
endmodule
"#,
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    assert_eq!(top.get_string(VPI_NAME), Some("hier_top"));
    let subs = top.many(VPI_MODULE);
    assert_eq!(subs.len(), 1);
    let u0 = reloaded.node(subs[0]);
    assert_eq!(u0.get_string(VPI_NAME), Some("u0"));
    assert_eq!(u0.get_string(VPI_DEF_NAME), Some("work@adder"));
    let pas = u0.many(VPI_PARAM_ASSIGN);
    assert_eq!(pas.len(), 1);
    let rhs = reloaded.node(reloaded.node(pas[0]).get_ref_field("Rhs").unwrap());
    assert_eq!(rhs.get_string_field("VpiValue"), Some("INT:16"));
    for &p in u0.many(VPI_PORT) {
        assert!(reloaded.node(p).get_ref_field("High_conn").is_some());
    }
}

#[test]
fn uhdm_generate_for_and_if() {
    let tree = parse_ok(
        r#"module gen_top (
    input  logic [3:0] a,
    output logic [3:0] y
);
    genvar i;
    generate
        for (i = 0; i < 4; i = i + 1) begin : g
            if (i == 0) begin : b0
                assign y[i] = ~a[i];
            end else begin : b1
                assign y[i] = a[i];
            end
        end
    endgenerate
endmodule
"#,
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let arrays = top.get_list_field("Gen_scope_arrays");
    assert_eq!(arrays.len(), 1);
    let scopes = reloaded.node(arrays[0]).get_list_field("Gen_scopes");
    assert_eq!(scopes.len(), 4);
    let pa0 = reloaded.node(reloaded.node(scopes[0]).get_list_field("Param_assigns")[0]);
    assert!(pa0.line_no > 0, "genvar param needs lexical coordinates");
}

#[test]
fn uhdm_packed_struct_and_enum() {
    let tree = parse_ok(
        r#"typedef struct packed {
    logic       valid;
    logic [7:0] data;
} pkt_t;

module struct_top (
    input  pkt_t       p,
    output logic       v,
    output logic [7:0] d
);
    always_comb begin
        v = p.valid;
        d = p.data;
    end
endmodule
"#,
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let count = |t: UhdmObjectType| {
        reloaded
            .all_nodes()
            .iter()
            .filter(|n| n.object_type() == t)
            .count()
    };
    assert_eq!(count(UhdmObjectType::StructTypespec), 1);
    assert_eq!(count(UhdmObjectType::TypespecMember), 2);
    assert_eq!(count(UhdmObjectType::HierPath), 2);
}

#[test]
fn uhdm_unpacked_memory_and_clog2() {
    let tree = parse_ok(
        r#"module sync_fifo #(parameter int WIDTH = 32, parameter int DEPTH = 16) (
    input  logic clk,
    input  logic wr_en,
    input  logic [WIDTH-1:0] wr_data,
    output logic [WIDTH-1:0] rd_data
);
    localparam int PTR_W = $clog2(DEPTH);
    logic [WIDTH-1:0] mem [0:DEPTH-1];
    logic [PTR_W-1:0] ptr;
    always_ff @(posedge clk) begin
        if (wr_en) mem[ptr] <= wr_data;
    end
    assign rd_data = mem[ptr];
endmodule
"#,
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let count = |t: UhdmObjectType| {
        reloaded
            .all_nodes()
            .iter()
            .filter(|n| n.object_type() == t)
            .count()
    };
    assert_eq!(count(UhdmObjectType::ArrayVar), 1);
    assert_eq!(count(UhdmObjectType::ArrayTypespec), 1);
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let mut found_ptr_w = false;
    for &pa_id in top.many(VPI_PARAM_ASSIGN) {
        let pa = reloaded.node(pa_id);
        let lhs = reloaded.node(pa.get_ref_field("Lhs").unwrap());
        if lhs.get_string(VPI_NAME) == Some("PTR_W") {
            let rhs = reloaded.node(pa.get_ref_field("Rhs").unwrap());
            assert_eq!(rhs.get_string_field("VpiValue"), Some("INT:4"));
            found_ptr_w = true;
        }
    }
    assert!(found_ptr_w, "expected PTR_W = $clog2(16) = 4");
}

#[test]
fn uhdm_bind_fpv_wrapper_auto_elaboration() {
    let tree = parse_ok(
        r#"module dut_checker (
    input logic clk,
    input logic [7:0] x
);
endmodule

module dut (
    input logic clk,
    input logic [7:0] x,
    output logic [7:0] y
);
    assign y = x;
endmodule

module dut_bind_fpv;
    bind dut dut_checker u_chk (.clk(clk), .x(x));
endmodule
"#,
    );
    let mut opts = ElaborationOptions::new();
    opts.top_module = "dut".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let design = reloaded.node(reloaded.designs()[0]);
    let tops = design.many(UHDM_TOP_MODULES);
    assert_eq!(tops.len(), 1);
    let dut = reloaded.node(tops[0]);
    assert_eq!(dut.get_string(VPI_NAME), Some("dut"));
    assert_eq!(design.many(UHDM_ALL_MODULES).len(), 2);
    let bound_subs = dut.many(VPI_MODULE);
    assert_eq!(bound_subs.len(), 1);
    let chk = reloaded.node(bound_subs[0]);
    assert_eq!(chk.get_string(VPI_NAME), Some("u_chk"));
    assert_eq!(chk.get_string(VPI_DEF_NAME), Some("work@dut_checker"));
    assert_eq!(chk.many(VPI_PORT).len(), 2);
    for &p in chk.many(VPI_PORT) {
        assert!(reloaded.node(p).get_ref_field("High_conn").is_some());
    }
}

#[test]
fn uhdm_multidim_unpacked_array_flattening() {
    let tree = parse_ok(
        r#"module rf_2d (
    input  logic       clk,
    input  logic [1:0] bank,
    input  logic [2:0] idx,
    input  logic [31:0] wdata,
    output logic [31:0] rdata_dyn,
    output logic [31:0] rdata_const
);
    logic [31:0] rf [0:3][0:7];
    always_ff @(posedge clk) begin
        rf[bank][idx] <= wdata;
    end
    assign rdata_dyn = rf[bank][idx];
    assign rdata_const = rf[2][5];
endmodule
"#,
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let arrs: Vec<_> = reloaded
        .all_nodes()
        .iter()
        .filter(|n| n.object_type() == UhdmObjectType::ArrayVar)
        .collect();
    assert_eq!(arrs.len(), 1);
    let ranges = arrs[0].get_list_field("Ranges");
    assert_eq!(ranges.len(), 1);
    let r0 = reloaded.node(ranges[0]);
    assert_eq!(
        reloaded
            .node(r0.get_ref_field("Left_expr").unwrap())
            .get_string_field("VpiValue"),
        Some("INT:0")
    );
    assert_eq!(
        reloaded
            .node(r0.get_ref_field("Right_expr").unwrap())
            .get_string_field("VpiValue"),
        Some("INT:31")
    );
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let cas = top.many(VPI_CONT_ASSIGN);
    assert_eq!(cas.len(), 2);
    let const_bs = reloaded.node(reloaded.node(cas[1]).get_ref_field("Rhs").unwrap());
    assert_eq!(const_bs.object_type(), UhdmObjectType::BitSelect);
    assert_eq!(
        reloaded
            .node(const_bs.get_ref_field("VpiIndex").unwrap())
            .get_string_field("VpiValue"),
        Some("UINT:21")
    );
}

#[test]
fn uhdm_power_and_zero_count_concat() {
    let tree = parse_ok(
        r#"module lzc_serv #(parameter int LEVELS = 4, parameter int W = 8) (
    input  logic [3:0] a,
    input  logic [3:0] b,
    output logic [7:0] y,
    output logic [15:0] rep_y,
    output logic [7:0] pow_out
);
    localparam int N = 2 ** LEVELS;
    assign y = {a, {(W - W){1'b0}}, b};
    assign rep_y = {2{a, b}};
    assign pow_out = 2 ** 3;
endmodule
"#,
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let mut found_n = false;
    for &pa_id in top.many(VPI_PARAM_ASSIGN) {
        let pa = reloaded.node(pa_id);
        let lhs = reloaded.node(pa.get_ref_field("Lhs").unwrap());
        if lhs.get_string(VPI_NAME) == Some("N") {
            let rhs = reloaded.node(pa.get_ref_field("Rhs").unwrap());
            assert_eq!(rhs.get_string_field("VpiValue"), Some("INT:16"));
            found_n = true;
        }
    }
    assert!(found_n, "expected N = 2**4 = 16");
    let cas = top.many(VPI_CONT_ASSIGN);
    assert_eq!(cas.len(), 3);
    let concat_rhs = reloaded.node(reloaded.node(cas[0]).get_ref_field("Rhs").unwrap());
    assert_eq!(concat_rhs.get_int(VPI_OP_TYPE), Some(VPI_CONCAT_OP as i64));
    assert_eq!(concat_rhs.many(VPI_OPERAND).len(), 2);
    let rep_rhs = reloaded.node(reloaded.node(cas[1]).get_ref_field("Rhs").unwrap());
    assert_eq!(
        rep_rhs.get_int(VPI_OP_TYPE),
        Some(VPI_MULTI_CONCAT_OP as i64)
    );
    assert_eq!(rep_rhs.many(VPI_OPERAND).len(), 2);
    let pow_rhs = reloaded.node(reloaded.node(cas[2]).get_ref_field("Rhs").unwrap());
    assert_eq!(pow_rhs.object_type(), UhdmObjectType::Constant);
    assert_eq!(pow_rhs.get_string_field("VpiValue"), Some("UINT:8"));
}

#[test]
fn uhdm_full_case_parallel_case_and_latch() {
    let tree = parse_ok(
        r#"module picorv_case (
    input  logic [1:0] sel,
    input  logic       en,
    input  logic [7:0] d,
    output logic [7:0] q,
    output logic [7:0] y
);
    always_comb begin
        (* full_case, parallel_case *)
        case (sel)
            2'b00: y = 8'h11;
            2'b01: y = 8'h22;
            2'b10: y = 8'h33;
            2'b11: y = 8'h44;
        endcase
    end
    always_latch begin
        if (en) q = d;
    end
endmodule
"#,
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let cases: Vec<_> = reloaded
        .all_nodes()
        .iter()
        .filter(|n| n.object_type() == UhdmObjectType::CaseStmt)
        .collect();
    assert_eq!(cases.len(), 1);
    assert_eq!(
        cases[0].get_int(VPI_QUALIFIER),
        Some(VPI_UNIQUE_QUALIFIER as i64)
    );
    let attrs = cases[0].many(VPI_ATTRIBUTE);
    assert_eq!(attrs.len(), 2);
    assert_eq!(reloaded.node(attrs[0]).get_string(VPI_NAME), Some("full_case"));
    assert_eq!(
        reloaded.node(attrs[1]).get_string(VPI_NAME),
        Some("parallel_case")
    );
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let procs = top.many(VPI_PROCESS);
    assert_eq!(procs.len(), 2);
    assert_eq!(
        reloaded.node(procs[1]).get_int(VPI_ALWAYS_TYPE),
        Some(VPI_ALWAYS_LATCH as i64)
    );
}

#[test]
fn uhdm_single_unit_cross_file_macros() {
    let mut sm = slang::text::SourceManager::new();
    let b0 = sm.assign_text_with_name("macros.svh", "`define MY_W 12\n");
    let b1 = sm.assign_text_with_name(
        "su_top.sv",
        "module su_top(input logic [`MY_W-1:0] a, output logic [`MY_W-1:0] b);\n  assign b = a;\nendmodule\n",
    );
    let tree = SyntaxTree::from_buffers(&[b0, b1], sm, slang::syntax::ParseOptions::default());
    assert!(
        !tree.diagnostics().has_errors(),
        "unexpected errors: {}",
        tree.format_diagnostics()
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let mut found_a = false;
    for &vid in top.many(VPI_VARIABLES) {
        let v = reloaded.node(vid);
        if v.get_string(VPI_NAME) == Some("a") {
            assert_eq!(v.get_int(VPI_SIZE), Some(12));
            found_a = true;
        }
    }
    assert!(found_a, "expected 12-bit signal 'a' from cross-file macro");
}

#[test]
fn uhdm_yosys_global_clock_and_decl_attrs() {
    let tree = parse_ok(
        r#"module gclk_mod (
    (* gclk *) input logic ext_clk,
    input logic d,
    output logic q1,
    output logic q2
);
    (* anyconst *) logic [7:0] c_val;
    (* anyseq *) wire s_val;
    always @($global_clock) q1 <= d;
    always @($global_clock) q2 <= q1;
endmodule
"#,
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let mut gclk_count = 0usize;
    let mut saw_c_attr = false;
    let mut saw_ext_attr = false;
    let mut saw_s_attr = false;
    for &vid in top.many(VPI_VARIABLES) {
        let v = reloaded.node(vid);
        match v.get_string(VPI_NAME) {
            Some("__vf_gbl_clk") => {
                gclk_count += 1;
                let attrs = v.many(VPI_ATTRIBUTE);
                assert_eq!(attrs.len(), 1);
                assert_eq!(reloaded.node(attrs[0]).get_string(VPI_NAME), Some("gclk"));
            }
            Some("c_val") => {
                for &aid in v.many(VPI_ATTRIBUTE) {
                    if reloaded.node(aid).get_string(VPI_NAME) == Some("anyconst") {
                        saw_c_attr = true;
                    }
                }
            }
            Some("ext_clk") => {
                for &aid in v.many(VPI_ATTRIBUTE) {
                    if reloaded.node(aid).get_string(VPI_NAME) == Some("gclk") {
                        saw_ext_attr = true;
                    }
                }
            }
            _ => {}
        }
    }
    for &nid in top.many(VPI_NET) {
        let n = reloaded.node(nid);
        if n.get_string(VPI_NAME) == Some("s_val") {
            for &aid in n.many(VPI_ATTRIBUTE) {
                if reloaded.node(aid).get_string(VPI_NAME) == Some("anyseq") {
                    saw_s_attr = true;
                }
            }
        }
    }
    assert_eq!(gclk_count, 1);
    assert!(saw_c_attr, "expected anyconst attribute on c_val");
    assert!(saw_ext_attr, "expected gclk attribute on ext_clk");
    assert!(saw_s_attr, "expected anyseq attribute on s_val");
    let procs = top.many(VPI_PROCESS);
    assert_eq!(procs.len(), 2);
    for &pid in procs {
        let ec = reloaded.node(reloaded.node(pid).get_ref_field("Stmt").unwrap());
        assert_eq!(ec.object_type(), UhdmObjectType::EventControl);
        let cond = reloaded.node(ec.get_ref_field("VpiCondition").unwrap());
        assert_eq!(cond.get_int(VPI_OP_TYPE), Some(VPI_POSEDGE_OP as i64));
        let op0 = reloaded.node(cond.many(VPI_OPERAND)[0]);
        assert_eq!(op0.get_string(VPI_NAME), Some("__vf_gbl_clk"));
    }
}

#[test]
fn uhdm_const_if_shortcircuit_pow2_shift_and_param_override() {
    let tree = parse_ok(
        r#"module ptest #(parameter int W = 8, parameter int EN = 1) (
    input  logic [2:0] sh,
    output logic [W-1:0] y,
    output logic [W-1:0] p
);
    always_comb begin
        if (EN)
            y = '1;
        else
            y = '0;
    end
    assign p = 2 ** sh;
endmodule
"#,
    );
    let mut opts = ElaborationOptions::new();
    opts.top_module = "ptest".to_string();
    opts.param_overrides.insert("W".to_string(), 16);
    opts.param_overrides.insert("EN".to_string(), 0);
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let mut found_y = false;
    for &vid in top.many(VPI_VARIABLES) {
        let v = reloaded.node(vid);
        if v.get_string(VPI_NAME) == Some("y") {
            assert_eq!(v.get_int(VPI_SIZE), Some(16));
            found_y = true;
        }
    }
    assert!(found_y, "expected 16-bit overridden port y");
    assert_eq!(
        reloaded
            .all_nodes()
            .iter()
            .filter(|n| matches!(
                n.object_type(),
                UhdmObjectType::IfElse | UhdmObjectType::IfStmt
            ))
            .count(),
        0
    );
    let cas = top.many(VPI_CONT_ASSIGN);
    assert_eq!(cas.len(), 1);
    let rhs = reloaded.node(reloaded.node(cas[0]).get_ref_field("Rhs").unwrap());
    assert_eq!(rhs.get_int(VPI_OP_TYPE), Some(VPI_L_SHIFT_OP as i64));
    let ops = rhs.many(VPI_OPERAND);
    assert_eq!(ops.len(), 2);
    assert_eq!(reloaded.node(ops[0]).get_string_field("VpiValue"), Some("UINT:1"));
    assert_eq!(reloaded.node(ops[1]).get_string(VPI_NAME), Some("sh"));
}
