use vfe::syntax::SyntaxTree;
use vfe::uhdm::capnp_wire::CapnpPackedStream;
use vfe::uhdm::vpi::*;
use vfe::uhdm::{ElaborationOptions, UhdmDatabase, UhdmElaborator, UhdmObjectType};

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
fn uhdm_function_ports_inherit_type_and_direction() {
    let tree = parse_ok(
        r#"module fp_top(input logic [3:0] i, output logic [7:0] o);
    function integer paeth(input integer a, b, c);
        paeth = a + b - c;
    endfunction
    function [13:0] hsh(input [7:0] a, b, c);
        hsh = {6'b0, a} ^ {6'b0, b} ^ {6'b0, c};
    endfunction
    assign o = paeth(i, 1, 2) + hsh(i, 3, 4);
endmodule
"#,
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let mut checked = 0;
    for f in top.get_list_field("Task_funcs") {
        let f = reloaded.node(*f);
        let ios = f.get_list_field("Io_decls");
        assert_eq!(ios.len(), 3);
        let actual_class = |id: usize| -> &'static str {
            let io = reloaded.node(ios[id]);
            let rts = reloaded.node(io.get_ref_field("Typespec").expect("io typespec"));
            reloaded.node(rts.get_ref_field("Actual_typespec").expect("actual typespec")).class_name()
        };
        let first = actual_class(0);
        for i in 0..3 {
            assert_eq!(actual_class(i), first, "inherited port type");
            assert_eq!(reloaded.node(ios[i]).get_int_field("VpiDirection"), Some(1), "inherited input direction");
            checked += 1;
        }
    }
    assert_eq!(checked, 6);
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
    let mut sm = vfe::text::SourceManager::new();
    let b0 = sm.assign_text_with_name("macros.svh", "`define MY_W 12\n");
    let b1 = sm.assign_text_with_name(
        "su_top.sv",
        "module su_top(input logic [`MY_W-1:0] a, output logic [`MY_W-1:0] b);\n  assign b = a;\nendmodule\n",
    );
    let tree = SyntaxTree::from_buffers(&[b0, b1], sm, vfe::syntax::ParseOptions::default());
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
fn procedural_conditions_are_preserved() {
    // Parameter evaluation must not erase width-sensitive runtime checks.
    let tree = parse_ok(r#"module t #(parameter IMAGE=""); initial begin
    if (IMAGE != "") $stop;
    if ("other" == IMAGE) $stop;
    if ((5'b10110 << 2) != 5'b11000) $stop;
    if ((3'sb111 >>> 3) != -1) $stop;
    if ((4'b0010 <-> 4'b1000) != 1) $stop;
end endmodule"#);
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    assert_eq!(reloaded.all_nodes().iter()
        .filter(|node| node.object_type() == UhdmObjectType::IfStmt).count(), 3);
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

#[test]
fn uhdm_type_params_and_multidim_packed() {
    let tree = parse_ok(
        r#"typedef struct packed {
    logic [7:0] a;
    logic [7:0] b;
} pair_t;

module sub #(parameter type T = logic [7:0]) (
    input  T x,
    output logic [$bits(T)-1:0] y
);
    assign y = x;
endmodule

module top (
    input  logic [3:0][7:0] p,
    input  pair_t in_pair,
    output logic [7:0] byte2,
    output logic [15:0] out_pair
);
    assign byte2 = p[2];
    sub #(.T(pair_t)) u0 (.x(in_pair), .y(out_pair));
endmodule
"#,
    );
    let mut opts = ElaborationOptions::new();
    opts.top_module = "top".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let mut found_p = false;
    for &vid in top.many(VPI_VARIABLES) {
        let v = reloaded.node(vid);
        if v.get_string(VPI_NAME) == Some("p") {
            assert_eq!(v.get_int(VPI_SIZE), Some(32));
            found_p = true;
        }
    }
    assert!(found_p, "expected 32-bit flattened multi-dim packed p");
    let cas = top.many(VPI_CONT_ASSIGN);
    assert_eq!(cas.len(), 1);
    let rhs = reloaded.node(reloaded.node(cas[0]).get_ref_field("Rhs").unwrap());
    assert_eq!(rhs.object_type(), UhdmObjectType::PartSelect);
    assert_eq!(
        reloaded
            .node(rhs.get_ref_field("Left_range").unwrap())
            .get_string_field("VpiValue"),
        Some("UINT:23")
    );
    assert_eq!(
        reloaded
            .node(rhs.get_ref_field("Right_range").unwrap())
            .get_string_field("VpiValue"),
        Some("UINT:16")
    );
    assert!(
        reloaded
            .all_nodes()
            .iter()
            .any(|n| n.object_type() == UhdmObjectType::TypeParameter),
        "expected TypeParameter node"
    );
    let mods = top.many(VPI_MODULE);
    assert_eq!(mods.len(), 1);
    let sub = reloaded.node(mods[0]);
    let mut found_sub_y = false;
    for &vid in sub.many(VPI_VARIABLES) {
        let v = reloaded.node(vid);
        if v.get_string(VPI_NAME) == Some("y") {
            assert_eq!(v.get_int(VPI_SIZE), Some(16));
            found_sub_y = true;
        }
    }
    assert!(found_sub_y, "expected 16-bit $bits(T) output y in child instance");
}

#[test]
fn uhdm_sys_query_funcs_const_func_and_enum_ranges() {
    let tree = parse_ok(
        r#"package audit_pkg;
    localparam int PW = 6;
    typedef enum logic [2:0] { IDLE = 0, RUN[3] = 2 } state_t;
    function automatic int add1(input int v);
        return v + 1;
    endfunction
endpackage

module top (
    input  logic [7:0] bus,
    output logic [7:0] out_v
);
    import audit_pkg::PW;
    import audit_pkg::RUN2;
    function automatic int double_it(input int v);
        return v * 2;
    endfunction
    localparam int L = $left(bus);
    localparam int R = $right(bus);
    localparam int S = $size(bus);
    localparam int B = $bits(bus);
    localparam int C = $countones(8'b10110010);
    localparam int O = $onehot(4'b0100);
    localparam int E = RUN2;
    localparam int F1 = double_it(PW);
    localparam int F2 = audit_pkg::add1(PW);
    assign out_v = bus;
endmodule
"#,
    );
    let mut opts = ElaborationOptions::new();
    opts.top_module = "top".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let mut pvals = std::collections::HashMap::new();
    for &pid in top.many(VPI_PARAM_ASSIGN) {
        let p = reloaded.node(pid);
        if let (Some(lid), Some(rid)) = (p.get_ref_field("Lhs"), p.get_ref_field("Rhs")) {
            if let (Some(k), Some(v)) = (
                reloaded.node(lid).get_string(VPI_NAME),
                reloaded.node(rid).get_string_field("VpiValue"),
            ) {
                pvals.insert(k.to_string(), v.to_string());
            }
        }
    }
    assert_eq!(pvals.get("L").map(String::as_str), Some("INT:7"));
    assert_eq!(pvals.get("R").map(String::as_str), Some("INT:0"));
    assert_eq!(pvals.get("S").map(String::as_str), Some("INT:8"));
    assert_eq!(pvals.get("B").map(String::as_str), Some("INT:8"));
    assert_eq!(pvals.get("C").map(String::as_str), Some("INT:4"));
    assert_eq!(pvals.get("O").map(String::as_str), Some("INT:1"));
    assert_eq!(pvals.get("E").map(String::as_str), Some("INT:4"));
    assert_eq!(pvals.get("F1").map(String::as_str), Some("INT:12"));
    assert_eq!(pvals.get("F2").map(String::as_str), Some("INT:7"));
}

#[test]
fn uhdm_inside_assign_pattern_streaming_and_port_defaults() {
    let tree = parse_ok(
        r#"typedef struct packed {
    logic [7:0] hi;
    logic [7:0] lo;
} s_t;

module sub_def (
    input  logic [7:0] a = 8'hAA,
    output logic [7:0] y
);
    assign y = a;
endmodule

module top (
    input  logic [3:0]  a,
    input  logic [7:0]  b,
    input  logic [31:0] x,
    output logic        in_hit,
    output logic [3:0]  ci_out,
    output s_t          st_out,
    output logic [31:0] rev_out,
    output logic [7:0]  def_out
);
    assign in_hit = a inside {4'd0, [4'd4:4'd7], 4'd9};
    always_comb begin
        case (a) inside
            [4'd2:4'd4]: ci_out = 4'd1;
            default:     ci_out = 4'd0;
        endcase
    end
    assign st_out = s_t'{lo: 8'h5A, hi: b};
    assign rev_out = {<< 8 {x}};
    sub_def u_def (.y(def_out));
endmodule
"#,
    );
    let mut opts = ElaborationOptions::new();
    opts.top_module = "top".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let cas = top.many(VPI_CONT_ASSIGN);
    assert_eq!(cas.len(), 3);
    assert_eq!(
        reloaded
            .node(reloaded.node(cas[0]).get_ref_field("Rhs").unwrap())
            .get_int(VPI_OP_TYPE),
        Some(VPI_LOG_OR_OP as i64)
    );
    let st_rhs = reloaded.node(reloaded.node(cas[1]).get_ref_field("Rhs").unwrap());
    assert_eq!(st_rhs.get_int(VPI_OP_TYPE), Some(VPI_CONCAT_OP as i64));
    let st_ops = st_rhs.many(VPI_OPERAND);
    assert_eq!(st_ops.len(), 2);
    assert_eq!(reloaded.node(st_ops[0]).get_string(VPI_NAME), Some("b"));
    assert_eq!(
        reloaded.node(st_ops[1]).get_string_field("VpiValue"),
        Some("HEX:5a")
    );
    let rev_rhs = reloaded.node(reloaded.node(cas[2]).get_ref_field("Rhs").unwrap());
    assert_eq!(rev_rhs.get_int(VPI_OP_TYPE), Some(VPI_CONCAT_OP as i64));
    let rev_ops = rev_rhs.many(VPI_OPERAND);
    assert_eq!(rev_ops.len(), 4);
    assert_eq!(
        reloaded
            .node(reloaded.node(rev_ops[0]).get_ref_field("Left_range").unwrap())
            .get_string_field("VpiValue"),
        Some("UINT:7")
    );
    assert_eq!(
        reloaded
            .node(reloaded.node(rev_ops[3]).get_ref_field("Left_range").unwrap())
            .get_string_field("VpiValue"),
        Some("UINT:31")
    );
    let citems: Vec<_> = reloaded
        .all_nodes()
        .iter()
        .filter(|n| n.object_type() == UhdmObjectType::CaseItem)
        .collect();
    assert!(!citems.is_empty());
    let bounds = citems[0].many(VPI_EXPR);
    assert_eq!(bounds.len(), 1);
    let range = reloaded.node(bounds[0]);
    for (field, expected) in [("Left_expr", "DEC:2"), ("Right_expr", "DEC:4")] {
        let value = reloaded.node(range.get_ref_field(field).unwrap());
        assert_eq!(value.get_string_field("VpiValue"), Some(expected));
    }
    let sub_mods = top.many(VPI_MODULE);
    assert_eq!(sub_mods.len(), 1);
    let mut bound_default = false;
    for &pid in reloaded.node(sub_mods[0]).many(VPI_PORT) {
        let p = reloaded.node(pid);
        if p.get_string(VPI_NAME) == Some("a") {
            let hc = reloaded.node(p.get_ref_field("High_conn").expect("default High_conn"));
            assert_eq!(hc.get_string_field("VpiValue"), Some("HEX:aa"));
            bound_default = true;
        }
    }
    assert!(bound_default, "expected port a with bound default");
}

#[test]
fn uhdm_foreach_do_while_immediate_assert_and_sv2023_diag() {
    let tree = parse_ok(
        r#"module top (
    input  logic [7:0] a,
    output logic [7:0] sum
);
    logic [7:0] arr [0:3];
    localparam int ARR_SZ = $size(arr);
    localparam int ARR_BITS = $bits(arr);
    always_comb begin
        sum = 8'd0;
        foreach (arr[i]) begin
            arr[i] = a + i[7:0];
            sum = sum + arr[i];
        end
        do begin
            if (a == 8'd0) break;
            if (a == 8'd1) continue;
            sum = sum + 8'd1;
        end while (1'b0);
        p_nz: assert (a != 8'hFF);
        assume (a != 8'hFE);
        cover (a == 8'h00);
    end
endmodule
"#,
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let count = |ot: UhdmObjectType| {
        reloaded
            .all_nodes()
            .iter()
            .filter(|n| n.object_type() == ot)
            .count()
    };
    assert!(count(UhdmObjectType::ForStmt) >= 1, "expected foreach->ForStmt");
    assert!(count(UhdmObjectType::DoWhile) >= 1, "expected DoWhile");
    assert!(count(UhdmObjectType::BreakStmt) >= 1, "expected BreakStmt");
    assert!(count(UhdmObjectType::ContinueStmt) >= 1, "expected ContinueStmt");
    assert_eq!(count(UhdmObjectType::ImmediateAssert), 1);
    assert_eq!(count(UhdmObjectType::ImmediateAssume), 1);
    assert_eq!(count(UhdmObjectType::ImmediateCover), 1);
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);
    let mut pvals = std::collections::HashMap::new();
    for &pid in top.many(VPI_PARAM_ASSIGN) {
        let p = reloaded.node(pid);
        if let (Some(lid), Some(rid)) = (p.get_ref_field("Lhs"), p.get_ref_field("Rhs")) {
            if let (Some(k), Some(v)) = (
                reloaded.node(lid).get_string(VPI_NAME),
                reloaded.node(rid).get_string_field("VpiValue"),
            ) {
                pvals.insert(k.to_string(), v.to_string());
            }
        }
    }
    assert_eq!(pvals.get("ARR_SZ").map(String::as_str), Some("INT:4"));
    assert_eq!(pvals.get("ARR_BITS").map(String::as_str), Some("INT:32"));

    let bad = SyntaxTree::from_text(r#"module m; localparam string S = """hi"""; endmodule"#);
    let diag_str = bad.format_diagnostics();
    assert!(
        diag_str.contains("version 1800-2017"),
        "expected formatted version 1800-2017, got: {diag_str}"
    );
    assert!(
        !diag_str.contains("{}"),
        "unexpected unformatted placeholder in diag: {diag_str}"
    );
}

#[test]
fn uhdm_const_user_func_folding_and_lfsr_matrix() {
    let tree = parse_ok(
        r#"module mini_lfsr #(
    parameter LFSR_WIDTH = 32,
    parameter LFSR_POLY = 32'h04c11db7,
    parameter LFSR_CONFIG = "GALOIS",
    parameter DATA_WIDTH = 64,
    parameter STYLE = "AUTO"
) (
    input  wire [7:0] dyn_in,
    output wire [7:0] dyn_out,
    output wire [LFSR_WIDTH+DATA_WIDTH-1:0] m0,
    output wire [LFSR_WIDTH+DATA_WIDTH-1:0] m1,
    output wire [LFSR_WIDTH+DATA_WIDTH-1:0] m2,
    output wire [LFSR_WIDTH+DATA_WIDTH-1:0] m3
);
    localparam STYLE_INT = (STYLE == "AUTO") ? "REDUCTION" : STYLE;

    function [LFSR_WIDTH+DATA_WIDTH-1:0] lfsr_mask(input [31:0] index);
        reg [LFSR_WIDTH-1:0] lfsr_mask_state [LFSR_WIDTH-1:0];
        reg [DATA_WIDTH-1:0] lfsr_mask_data [LFSR_WIDTH-1:0];
        reg [LFSR_WIDTH-1:0] state_val;
        reg [DATA_WIDTH-1:0] data_val;
        reg [DATA_WIDTH-1:0] data_mask;
        integer i, j;
        begin
            for (i = 0; i < LFSR_WIDTH; i = i + 1) begin
                lfsr_mask_state[i] = 0;
                lfsr_mask_state[i][i] = 1'b1;
                lfsr_mask_data[i] = 0;
            end
            for (data_mask = {1'b1, {DATA_WIDTH-1{1'b0}}}; data_mask != 0; data_mask = data_mask >> 1) begin
                if (LFSR_CONFIG == "GALOIS") begin
                    state_val = lfsr_mask_state[LFSR_WIDTH-1];
                    data_val = lfsr_mask_data[LFSR_WIDTH-1] ^ data_mask;
                    for (j = LFSR_WIDTH-1; j > 0; j = j - 1) begin
                        if (LFSR_POLY & (1 << j)) begin
                            lfsr_mask_state[j] = lfsr_mask_state[j-1] ^ state_val;
                            lfsr_mask_data[j] = lfsr_mask_data[j-1] ^ data_val;
                        end else begin
                            lfsr_mask_state[j] = lfsr_mask_state[j-1];
                            lfsr_mask_data[j] = lfsr_mask_data[j-1];
                        end
                    end
                    lfsr_mask_state[0] = state_val;
                    lfsr_mask_data[0] = data_val;
                end
            end
            lfsr_mask = {lfsr_mask_data[index], lfsr_mask_state[index]};
        end
    endfunction

    function [7:0] add1(input [7:0] x);
        add1 = x + 8'd1;
    endfunction

    assign dyn_out = add1(dyn_in);

    wire [LFSR_WIDTH+DATA_WIDTH-1:0] masks [0:3];
    genvar n;
    generate
        if (STYLE_INT == "REDUCTION") begin : gen_red
            for (n = 0; n < 4; n = n + 1) begin : loop_n
                wire [LFSR_WIDTH+DATA_WIDTH-1:0] mask = lfsr_mask(n);
                assign masks[n] = mask;
            end
        end
    endgenerate

    assign m0 = masks[0];
    assign m1 = masks[1];
    assign m2 = masks[2];
    assign m3 = masks[3];
endmodule
"#,
    );
    let mut opts = ElaborationOptions::new();
    opts.top_module = "mini_lfsr".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");

    let calls: Vec<_> = reloaded
        .all_nodes()
        .iter()
        .filter(|n| n.object_type() == UhdmObjectType::FuncCall)
        .collect();
    assert_eq!(calls.len(), 1);
    assert_eq!(calls[0].get_string(VPI_NAME), Some("add1"));

    let mut folded_hex = Vec::new();
    for ca in reloaded
        .all_nodes()
        .iter()
        .filter(|n| n.object_type() == UhdmObjectType::ContAssign)
    {
        if let (Some(lid), Some(rid)) = (ca.get_ref_field("Lhs"), ca.get_ref_field("Rhs")) {
            let lhs = reloaded.node(lid);
            let rhs = reloaded.node(rid);
            if lhs.get_string(VPI_NAME) == Some("mask")
                && rhs.object_type() == UhdmObjectType::Constant
            {
                assert_eq!(rhs.get_int_field("VpiSize"), Some(96));
                assert_eq!(rhs.get_int_field("VpiConstType"), Some(VPI_HEX_CONST as i64));
                folded_hex.push(rhs.get_string_field("VpiValue").unwrap_or("").to_string());
            }
        }
    }
    assert_eq!(
        folded_hex,
        vec![
            "HEX:b4e5b025f7011641b4e5b025",
            "HEX:dd2ed06e19033ac3dd2ed06e",
            "HEX:eb810f9c50763c70eb810f9",
            "HEX:1d7021f38a0ec78e1d7021f3",
        ]
    );
}

#[test]
fn uhdm_nested_concat_flatten_and_static_queries() {
    let sv = r#"
module m #(parameter int W = 8) (
    input  logic [W-1:0] a,
    input  logic [W-1:0] b,
    input  logic [W-1:0] c,
    output logic [3*W-1:0] y,
    output logic [$high(a):$low(a)] z
);
    localparam int SZ = $size(a);
    localparam int HI = $high(a);
    assign y = {a, {b, {0{a}}, c}};
    assign z = a;
endmodule
"#;
    let tree = parse_ok(sv);
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::default());
    let bytes = db.to_packed_bytes();
    let reloaded = UhdmDatabase::from_packed_bytes(&bytes).expect("capnp load");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);

    let cas = top.many(VPI_CONT_ASSIGN);
    assert_eq!(cas.len(), 2);
    let rhs_y = reloaded.node(reloaded.node(cas[0]).get_ref_field("Rhs").unwrap());
    assert_eq!(rhs_y.get_int(VPI_OP_TYPE), Some(VPI_CONCAT_OP as i64));
    let ops = rhs_y.many(VPI_OPERAND);
    assert_eq!(ops.len(), 3, "nested concat must flatten to 3 operands");
    assert_eq!(reloaded.node(ops[0]).get_string(VPI_NAME), Some("a"));
    assert_eq!(reloaded.node(ops[1]).get_string(VPI_NAME), Some("b"));
    assert_eq!(reloaded.node(ops[2]).get_string(VPI_NAME), Some("c"));

    let mut found_z = false;
    for &vid in top.many(VPI_VARIABLES) {
        let v = reloaded.node(vid);
        if v.get_string(VPI_NAME) == Some("z") {
            assert_eq!(v.get_int(VPI_SIZE), Some(8));
            found_z = true;
        }
    }
    assert!(found_z, "expected 8-bit port z from [$high(a):$low(a)]");
}

#[test]
fn uhdm_audit_regressions() {
    use vfe::uhdm::capnp_wire::CapnpMessageReader;
    use vfe::uhdm::schema::ROOT_DESIGNS_POINTER_SLOT;

    let tree = parse_ok(
        r#"module audit_top (
    input  logic [7:0] din,
    output logic [7:0] sum_out,
    output logic [31:0] udiv_out,
    output logic [7:0] se_out
);
    function automatic logic [7:0] sum2(input logic [7:0] a, b);
        return a + b;
    endfunction

    function automatic int unsigned udiv2(input int unsigned a, b);
        return a / b;
    endfunction

    function automatic logic [7:0] side_fx(input logic [7:0] x, output logic [7:0] y);
        y = x + 8'd1;
        return x;
    endfunction

    logic [7:0] tmp_y;
    assign sum_out  = sum2(8'h12, 8'h34);
    assign udiv_out = udiv2(32'h80000000, 32'd2);
    assign se_out   = side_fx(8'h05, tmp_y);
endmodule
"#,
    );
    let mut opts = ElaborationOptions::new();
    opts.top_module = "audit_top".to_string();
    let packed = UhdmElaborator::elaborate(&[&tree], &opts).to_packed_bytes();

    // 1. Verify RootDesignsPointerSlot (slot 0) is populated on the wire.
    let reader = CapnpMessageReader::from_packed_bytes(&packed).expect("valid reader");
    let root = reader.root_struct().expect("valid root struct");
    let dlist = root
        .get_list(ROOT_DESIGNS_POINTER_SLOT)
        .expect("root designs list");
    assert_eq!(dlist.len(), 1);

    let reloaded = UhdmDatabase::from_packed_bytes(&packed).expect("reload");
    assert_eq!(reloaded.designs().len(), 1);
    let design_id = reloaded.designs()[0];
    let top_id = reloaded.node(design_id).many(UHDM_TOP_MODULES)[0];
    let top = reloaded.node(top_id);
    assert_eq!(top.one(VPI_PARENT), Some(design_id));
    assert_eq!(top.get_int(VPI_TYPE), Some(VPI_MODULE as i64));

    // 2. side_fx has an output port -> MUST NOT fold; sum2 & udiv2 MUST fold.
    let calls: Vec<_> = reloaded
        .all_nodes()
        .iter()
        .filter(|n| n.object_type() == UhdmObjectType::FuncCall)
        .collect();
    assert_eq!(calls.len(), 1);
    assert_eq!(calls[0].get_string(VPI_NAME), Some("side_fx"));

    let mut ca_vals = std::collections::HashMap::new();
    for &cid in top.many(VPI_CONT_ASSIGN) {
        let ca = reloaded.node(cid);
        if let (Some(lid), Some(rid)) = (ca.get_ref_field("Lhs"), ca.get_ref_field("Rhs")) {
            let lhs = reloaded.node(lid);
            let rhs = reloaded.node(rid);
            if rhs.object_type() == UhdmObjectType::Constant {
                if let (Some(k), Some(v)) = (
                    lhs.get_string(VPI_NAME),
                    rhs.get_string_field("VpiValue"),
                ) {
                    ca_vals.insert(k.to_string(), v.to_string());
                }
            }
        }
    }
    assert_eq!(ca_vals.get("sum_out").map(String::as_str), Some("HEX:46"));
    assert_eq!(
        ca_vals.get("udiv_out").map(String::as_str),
        Some("HEX:40000000")
    );

    // 3. Verify Cap'n Proto bounds / zip-bomb rejection.
    assert!(CapnpPackedStream::unpack(&[0xFF, 0x01, 0x02]).is_err());
    assert!(CapnpPackedStream::unpack_with_limit(&[0x00, 0xFF], 128).is_err());
}

#[test]
fn uhdm_formal_silicon_parser_and_elaborator_regressions() {
    let src = r#"
module formal_regressions #(
    parameter int unsigned DataWidth = 8,
    parameter type data_t = logic [DataWidth-1:0]
) (
    input  wire        clk,
    input  wire        rst,
    input  wire        s0,
    input  wire        s1,
    input  wire [7:0]  a,
    input  wire [7:0]  b,
    input  wire [7:0]  c,
    input  wire        v,
    input  wire        stall,
    input  wire [3:0]  cnt,
    output wire [7:0]  y,
    output reg         zero,
    output reg  [3:0]  f_nreqs, f_nacks, f_outstanding
);
    // 1. Nested ternary ?: must NOT be parsed as Min:Typ:Max
    assign y = s0 ? (s1 ? a : b) : c;

    // 2. Parenthesized <= inside NBA RHS must be LessThanEqual (VPI_LE_OP), not NBA
    always @(posedge clk) begin
        zero <= (cnt <= 4'd1);
    end

    // 3. Empty assertion action block `;` must NOT steal enclosing if-else
    always @(posedge clk)
    if (rst)
        assume(!v);
    else if (stall)
    begin
        assume(v);
        assume(a == 8'h5a);
    end

    // 4. Packed array dimensions on user-defined typedef
    data_t [1:0] mem_d, mem_q;
    always_comb mem_d = mem_q;

    // 5. Verilog-2001 non-ANSI PortDeclaration inside function body
    function [7:0] mask_fn;
        input [7:0] x;
        input [7:0] m;
        mask_fn = x & m;
    endfunction

    // 6. Multi-declarator ANSI output ports f_nreqs, f_nacks, f_outstanding
    always @(posedge clk) begin
        f_nreqs <= cnt;
        f_nacks <= cnt;
        f_outstanding <= cnt;
    end
endmodule
"#;
    let tree = SyntaxTree::from_text(src);
    assert!(
        tree.diagnostics().is_empty(),
        "unexpected parse diagnostics: {:?}",
        tree.diagnostics()
    );
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let design = db.designs()[0];
    let top_id = db.node(design).get_list_field("TopModules")[0];
    let top = db.node(top_id);

    // 1. Verify nested ternary produced two VPI_CONDITION_OP operations
    let cond_ops = db
        .all_nodes()
        .iter()
        .filter(|n| {
            n.object_type() == UhdmObjectType::Operation
                && n.get_int_field("VpiOpType") == Some(VPI_CONDITION_OP as i64)
        })
        .count();
    assert_eq!(cond_ops, 2, "expected 2 nested VPI_CONDITION_OP nodes");

    // 2. Verify `(cnt <= 4'd1)` lowered to VPI_LE_OP
    let le_ops = db
        .all_nodes()
        .iter()
        .filter(|n| {
            n.object_type() == UhdmObjectType::Operation
                && n.get_int_field("VpiOpType") == Some(VPI_LE_OP as i64)
        })
        .count();
    assert_eq!(le_ops, 1, "expected 1 VPI_LE_OP for parenthesized <= inside NBA");

    // 3. Verify all 3 ImmediateAssume nodes exist (else-if not stolen by assume(!v);)
    let assumes = db
        .all_nodes()
        .iter()
        .filter(|n| n.object_type() == UhdmObjectType::ImmediateAssume)
        .count();
    assert_eq!(assumes, 3, "expected 3 ImmediateAssume nodes");

    // 4. Verify mem_d and mem_q exist as packed 16-bit LogicVars
    let mut found_mem_d = false;
    let mut found_mem_q = false;
    for &vid in top.get_list_field("Variables") {
        let vn = db.node(vid);
        let nm = vn.get_string_field("VpiName").unwrap_or("");
        if nm == "mem_d" || nm == "mem_q" {
            assert_eq!(vn.object_type(), UhdmObjectType::LogicVar);
            assert_eq!(vn.get_int_field("VpiSize"), Some(16));
            if nm == "mem_d" { found_mem_d = true; }
            if nm == "mem_q" { found_mem_q = true; }
        }
    }
    assert!(found_mem_d && found_mem_q, "expected packed typedef arrays mem_d and mem_q");

    // 5. Verify non-ANSI function PortDeclaration emitted 2 Io_decls
    let fn_id = top.get_list_field("Task_funcs")[0];
    let fn_ios = db.node(fn_id).get_list_field("Io_decls");
    assert_eq!(fn_ios.len(), 2, "expected 2 Io_decls for non-ANSI function mask_fn");

    // 6. Verify f_nreqs, f_nacks, f_outstanding ALL inherited output direction and 4-bit width
    for pname in ["f_nreqs", "f_nacks", "f_outstanding"] {
        let port_id = top
            .get_list_field("Ports")
            .iter()
            .copied()
            .find(|&pid| db.node(pid).get_string_field("VpiName") == Some(pname))
            .unwrap_or_else(|| panic!("missing port {pname}"));
        let pn = db.node(port_id);
        assert_eq!(pn.get_int_field("VpiDirection"), Some(VPI_OUTPUT as i64), "port {pname} dir");
        let lc = pn.get_ref_field("Low_conn").expect("Low_conn");
        let sig = db.node(lc).get_ref_field("Actual_group").unwrap_or(lc);
        assert_eq!(db.node(sig).get_int_field("VpiSize"), Some(4), "port {pname} width");
    }
}

#[test]
fn uhdm_scoped_packed_typedef_and_compliance_regressions() {
    let sv = r#"
package mem_pkg;
  typedef logic [7:0] data_t;
endpackage

module scoped_packed_top (
  input  logic clk,
  input  logic sel,
  input  mem_pkg::data_t [1:0] din,
  output mem_pkg::data_t [1:0] dout,
  output int cov_mod_id
);
  mem_pkg::data_t [1:0] mem_d;
  always_comb begin
    if (sel ? 1'b1 : 1'b0) begin
      mem_d = din;
    end else begin
      mem_d = '0;
    end
  end
  assign dout = mem_d;
  assign cov_mod_id = `SV_COV_MODULE;
endmodule
"#;
    let tree = parse_ok(sv);
    let mut opts = ElaborationOptions::new();
    opts.top_module = "scoped_packed_top".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);

    let mut found_mem_d = false;
    let mut found_dout = false;
    for &vid in top.many(VPI_VARIABLES) {
        let v = reloaded.node(vid);
        match v.get_string(VPI_NAME) {
            Some("mem_d") => {
                assert_eq!(v.get_int(VPI_SIZE), Some(16), "pkg::data_t [1:0] must be 16 bits");
                found_mem_d = true;
            }
            Some("dout") => {
                assert_eq!(v.get_int(VPI_SIZE), Some(16), "port pkg::data_t [1:0] must be 16 bits");
                found_dout = true;
            }
            _ => {}
        }
    }
    assert!(found_mem_d, "expected elaborated variable mem_d");
    assert!(found_dout, "expected elaborated port dout");
}

#[test]
fn uhdm_concurrent_sva_assertions_and_properties() {
    let sv = r#"
module sva_top (
    input logic clk,
    input logic rst,
    input logic req,
    input logic gnt,
    input logic ack
);
    sequence s_req_gnt;
        req ##[1:$] gnt;
    endsequence

    property p_liveness;
        @(posedge clk) disable iff (rst)
        req |-> s_eventually gnt;
    endproperty

    p_assert_live: assert property (p_liveness);
    p_assume_fair: assume property (@(posedge clk) disable iff (rst) req |=> ##2 ack);
    p_cover_seq:   cover property (@(posedge clk) disable iff (rst) s_req_gnt);
    p_repeat:      assert property (@(posedge clk) disable iff (rst) req[*2] |-> gnt);
    always_ff @(posedge clk) if (!$initstate) assert (req || !req);
endmodule
"#;
    let tree = parse_ok(sv);
    let mut opts = ElaborationOptions::new();
    opts.top_module = "sva_top".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    let reloaded = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let top = reloaded.node(reloaded.node(reloaded.designs()[0]).many(UHDM_TOP_MODULES)[0]);

    assert_eq!(top.get_list_field("Sequence_decls").len(), 1, "expected 1 SequenceDecl");
    assert_eq!(top.get_list_field("Property_decls").len(), 1, "expected 1 PropertyDecl");
    let assertions = top.get_list_field("Assertions");
    assert_eq!(assertions.len(), 4, "expected 4 concurrent assertions");

    assert_eq!(reloaded.node(assertions[0]).object_type(), UhdmObjectType::AssertStmt);
    assert_eq!(reloaded.node(assertions[0]).get_string_field("VpiName"), Some("p_assert_live"));
    assert_eq!(reloaded.node(assertions[1]).object_type(), UhdmObjectType::Assume);
    assert_eq!(reloaded.node(assertions[1]).get_string_field("VpiName"), Some("p_assume_fair"));
    assert_eq!(reloaded.node(assertions[2]).object_type(), UhdmObjectType::Cover);
    assert_eq!(reloaded.node(assertions[2]).get_string_field("VpiName"), Some("p_cover_seq"));
    assert_eq!(reloaded.node(assertions[3]).object_type(), UhdmObjectType::AssertStmt);
    assert_eq!(reloaded.node(assertions[3]).get_string_field("VpiName"), Some("p_repeat"));

    // Verify SVA opcodes survived roundtrip
    let has_op = |op: i32| {
        reloaded.all_nodes().iter().any(|n| {
            n.object_type() == UhdmObjectType::Operation
                && n.get_int_field("VpiOpType") == Some(op as i64)
        })
    };
    assert!(has_op(VPI_OVERLAP_IMPLY_OP), "expected VPI_OVERLAP_IMPLY_OP (|->)");
    assert!(has_op(VPI_NON_OVERLAP_IMPLY_OP), "expected VPI_NON_OVERLAP_IMPLY_OP (|=>)");
    assert!(has_op(VPI_S_EVENTUALLY_OP), "expected VPI_S_EVENTUALLY_OP (s_eventually)");
    assert!(has_op(VPI_CYCLE_DELAY_OP), "expected VPI_CYCLE_DELAY_OP (##)");
    assert!(has_op(VPI_CONSEC_REPEAT_OP), "expected VPI_CONSEC_REPEAT_OP ([*2])");

    // Verify PropertyInst, SequenceInst, and bare $initstate SysFuncCall resolved
    assert!(reloaded.all_nodes().iter().any(|n| n.object_type() == UhdmObjectType::PropertyInst));
    assert!(reloaded.all_nodes().iter().any(|n| n.object_type() == UhdmObjectType::SequenceInst));
    assert!(reloaded.all_nodes().iter().any(|n| {
        n.object_type() == UhdmObjectType::SysFuncCall
            && n.get_string_field("VpiName") == Some("$initstate")
    }), "expected bare $initstate SysFuncCall");
}

#[test]
fn uhdm_veloformal_dual_frontend_parity_regressions() {
    let sv = r#"
package parity_pkg;
    typedef enum logic [6:0] {
        OP_LOAD = 7'h03,
        OP_ADD  = 7'h33
    } op_e;

    function automatic logic [7:0] add_one(input logic [7:0] x);
        return x + 8'd1;
    endfunction
endpackage

interface bus_if;
    logic       req;
    logic       ack;
    logic [7:0] data;

    modport dev (
        input  req, data,
        output ack
    );
endinterface

module bus_dev (
    input  logic clk,
    bus_if.dev   bus
);
    assign bus.ack = bus.req;
endmodule

module parity_top #(
    parameter logic [7:0] FillOnes = '1
) (
    input  logic       clk,
    input  logic       a,
    input  logic       b,
    input  logic [1:0] idx,
    input  logic [7:0] din,
    output logic [7:0] y_lut,
    output logic [7:0] y_mat,
    output logic [7:0] y_fn,
    output logic [7:0] y_fill,
    output logic [7:0] y_pack,
    output logic [14:0] y_concat,
    output logic       y_imp,
    output logic       y_iff,
    output logic       y_let,
    output logic       y_ack
);
    import parity_pkg::*;

    localparam logic [7:0] LUT [0:3] = '{8'h11, 8'h22, 8'h33, 8'h44};
    localparam logic [7:0] MAT [0:1][0:1] = '{'{8'h01, 8'h02}, '{8'h03, 8'h04}};
    localparam logic [1:0][7:0] PACKED2D = {8'hAA, 8'h55};
    localparam logic [6:0] LOCAL_OP = 7'h17;

    assign y_lut    = LUT[idx];
    assign y_mat    = MAT[1][0];
    assign y_fn     = add_one(din);
    assign y_fill   = FillOnes;
    assign y_pack   = PACKED2D[1];
    assign y_concat = {1'b1, OP_ADD, LOCAL_OP};
    assign y_imp    = a -> b;
    assign y_iff    = a <-> b;

    let nz = (din != 8'd0);
    let eq_val(x, v) = (x == v);
    assign y_let = nz && eq_val(din, 8'h42);

    bus_if u_bus();
    assign u_bus.req  = a;
    assign u_bus.data = din;
    assign y_ack      = u_bus.ack;
    bus_dev u_dev (
        .clk (clk),
        .bus (u_bus.dev)
    );
endmodule
"#;
    let tree = parse_ok(sv);
    let mut opts = ElaborationOptions::new();
    opts.top_module = "parity_top".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    assert!(
        db.elaboration_errors().is_empty(),
        "unexpected elaboration errors: {:?}",
        db.elaboration_errors()
    );

    let design = db.node(db.designs()[0]);
    assert_eq!(design.get_list_field("AllPackages").len(), 1);
    let pkg = db.node(design.get_list_field("AllPackages")[0]);
    assert!(
        pkg.get_list_field("Task_funcs")
            .iter()
            .any(|&fid| db.node(fid).get_string_field("VpiName") == Some("add_one")),
        "expected package function add_one in Design::AllPackages"
    );

    let top = db.node(design.get_list_field("TopModules")[0]);

    // Check sized parameter FillOnes = '1 coerced to 8'hff, LOCAL_OP width = 7
    let mut param_sizes = std::collections::HashMap::new();
    for &pid in top.get_list_field("Parameters") {
        let pn = db.node(pid);
        if let Some(name) = pn.get_string_field("VpiName") {
            let rhs_val = pn
                .get_ref_field("Expr")
                .and_then(|eid| db.node(eid).get_string_field("VpiValue"))
                .unwrap_or("")
                .to_string();
            param_sizes.insert(name.to_string(), (pn.get_int_field("VpiSize"), rhs_val));
        }
    }
    assert_eq!(param_sizes.get("FillOnes"), Some(&(Some(8), "HEX:ff".to_string())));
    assert_eq!(param_sizes.get("LOCAL_OP"), Some(&(Some(7), "HEX:17".to_string())));

    // Check static folding of MAT[1][0] = 8'h03 and PACKED2D[1] = 8'hAA, plus -> and <-> ops
    let mut cont_rhs = std::collections::HashMap::new();
    for &cid in top.get_list_field("Cont_assigns") {
        let ca = db.node(cid);
        if let (Some(lid), Some(rid)) = (ca.get_ref_field("Lhs"), ca.get_ref_field("Rhs")) {
            if let Some(lname) = db.node(lid).get_string_field("VpiName") {
                cont_rhs.insert(lname.to_string(), rid);
            }
        }
    }
    assert_eq!(
        db.node(cont_rhs["y_mat"]).get_string_field("VpiValue"),
        Some("HEX:3")
    );
    assert_eq!(
        db.node(cont_rhs["y_pack"]).get_string_field("VpiValue"),
        Some("HEX:aa")
    );
    assert_eq!(
        db.node(cont_rhs["y_imp"]).get_int_field("VpiOpType"),
        Some(VPI_IMPLY_OP as i64)
    );
    assert_eq!(
        db.node(cont_rhs["y_iff"]).get_int_field("VpiOpType"),
        Some(VPI_IFF_OP as i64)
    );
    // y_lut should be a VPI_CONDITION_OP mux chain for dynamic LUT[idx]
    assert_eq!(
        db.node(cont_rhs["y_lut"]).get_int_field("VpiOpType"),
        Some(VPI_CONDITION_OP as i64)
    );
    // y_let should expand both `nz` and `eq_val(din, 8'h42)` with no unresolved RefObjs
    assert_eq!(
        db.node(cont_rhs["y_let"]).get_int_field("VpiOpType"),
        Some(VPI_LOG_AND_OP as i64)
    );
    // y_concat operand 1 (OP_ADD) must have VpiSize == 7, not 32
    let concat_ops = db.node(cont_rhs["y_concat"]).get_list_field("Operands");
    assert_eq!(concat_ops.len(), 3);
    assert_eq!(db.node(concat_ops[1]).get_int_field("VpiSize"), Some(7));

    // Check interface instance u_bus and modport-expanded u_dev child module
    let child_names: Vec<&str> = top
        .get_list_field("Modules")
        .iter()
        .filter_map(|&cid| db.node(cid).get_string_field("VpiName"))
        .collect();
    assert!(child_names.contains(&"u_bus"), "expected u_bus interface child");
    assert!(child_names.contains(&"u_dev"), "expected u_dev child");
    let u_dev_id = top
        .get_list_field("Modules")
        .iter()
        .copied()
        .find(|&cid| db.node(cid).get_string_field("VpiName") == Some("u_dev"))
        .unwrap();
    let u_dev_ports: Vec<(&str, Option<i64>, Option<&str>)> = db
        .node(u_dev_id)
        .get_list_field("Ports")
        .iter()
        .map(|&pid| {
            let pn = db.node(pid);
            let hc = pn
                .get_ref_field("High_conn")
                .and_then(|h| db.node(h).get_string_field("VpiFullName"));
            (
                pn.get_string_field("VpiName").unwrap_or(""),
                pn.get_int_field("VpiDirection"),
                hc,
            )
        })
        .collect();
    assert!(u_dev_ports.contains(&("bus.req", Some(VPI_INPUT as i64), Some("u_bus.req"))));
    assert!(u_dev_ports.contains(&("bus.ack", Some(VPI_OUTPUT as i64), Some("u_bus.ack"))));

    // Check unknown module diagnostic reporting
    let bad_tree = parse_ok("module bad_top; missing_sub u0(); endmodule");
    let bad_db = UhdmElaborator::elaborate(&[&bad_tree], &ElaborationOptions::new());
    assert!(
        bad_db
            .elaboration_errors()
            .iter()
            .any(|e| e.contains("missing_sub")),
        "expected unknown module error, got: {:?}",
        bad_db.elaboration_errors()
    );
}

#[test]
fn uhdm_static_audit_fixes_regressions() {
    let src = r#"
module audit_fixes (
    input  logic [7:0]        a,
    input  logic signed [7:0] sa,
    input  logic [0:3][7:0]   asc_p,
    output logic [15:0]       w_cast,
    output logic signed [7:0] s_cast,
    output logic [7:0]        u_cast,
    output logic [7:0]        asc_elem0,
    output logic [7:0]        case_out,
    output logic [63:0]       ashr0_out,
    output logic [7:0]        mixed_out
);
    // 1. ConstBits::ashr on 64-bit negative value with shift == 0 (was shift-by-64 panic / -1 corruption)
    localparam logic signed [63:0] NEG64 = 64'sh8000_0000_0000_0005;
    localparam logic signed [63:0] ASHR0 = NEG64 >>> 0;
    assign ashr0_out = ASHR0;

    // 2. IEEE 1800 §11.8.2 mixed signed/unsigned widening (4'sb1111 + 8'd0 == 8'h0F, NOT 8'hFF)
    localparam logic [7:0] MIXED = 4'sb1111 + 8'd0;
    assign mixed_out = MIXED;

    // 3. Non-constant CastExpression and SignedCastExpression emit VPI_CAST_OP
    assign w_cast = 16'(a);
    assign s_cast = signed'(a);
    assign u_cast = unsigned'(sa);

    // 4. Ascending multi-dim packed array: asc_p[0] is MSB [31:24], NOT [7:0]
    assign asc_elem0 = asc_p[0];

    // 5. case (...) inside preserves VPI_CASE_INSIDE
    always_comb begin
        case (a) inside
            8'b1???_0000: case_out = 8'hAA;
            default:      case_out = 8'h55;
        endcase
    end
endmodule
"#;
    let tree = parse_ok(src);
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    assert!(db.elaboration_errors().is_empty(), "{:?}", db.elaboration_errors());

    let top_id = db.node(db.designs()[0]).get_list_field("TopModules")[0];
    let top = db.node(top_id);

    // Verify ASHR0 == 64'h8000000000000005 and MIXED == 8'h0F
    let mut found_ashr0 = false;
    let mut found_mixed = false;
    for &paid in top.get_list_field("Param_assigns") {
        let pan = db.node(paid);
        let name = pan.get_ref_field("Lhs").and_then(|l| db.node(l).get_string_field("VpiName"));
        let val = pan.get_ref_field("Rhs").and_then(|r| db.node(r).get_string_field("VpiValue"));
        match name {
            Some("ASHR0") => {
                assert_eq!(val, Some("HEX:8000000000000005"));
                found_ashr0 = true;
            }
            Some("MIXED") => {
                assert_eq!(val, Some("HEX:f"));
                found_mixed = true;
            }
            _ => {}
        }
    }
    assert!(found_ashr0 && found_mixed);

    // Verify VPI_CAST_OP operations for w_cast (size 16), s_cast (signed), u_cast (unsigned)
    let mut cast_ops = 0;
    let mut saw_signed_cast = false;
    let mut saw_unsigned_cast = false;
    let mut saw_width_cast = false;
    for cn in db.all_nodes().iter().filter(|n| n.object_type() == UhdmObjectType::Operation) {
        if cn.get_int_field("VpiOpType") == Some(VPI_CAST_OP as i64) {
            cast_ops += 1;
            let sz = cn.get_int_field("VpiSize");
            if sz == Some(16) {
                saw_width_cast = true;
            } else if sz == Some(-1) {
                if let Some(ts) = cn.get_ref_field("Typespec") {
                    if db.node(ts).get_bool_field("VpiSigned") {
                        saw_signed_cast = true;
                    } else {
                        saw_unsigned_cast = true;
                    }
                }
            }
        }
    }
    assert_eq!(cast_ops, 3, "expected 3 VPI_CAST_OP nodes");
    assert!(saw_width_cast && saw_signed_cast && saw_unsigned_cast);

    // Verify asc_p[0] -> PartSelect [31:24]
    let mut saw_asc_slice = false;
    for ps in db.all_nodes().iter().filter(|n| n.object_type() == UhdmObjectType::PartSelect) {
        if ps.get_string_field("VpiName") == Some("asc_p") {
            let l = ps
                .get_ref_field("Left_range")
                .and_then(|c| db.node(c).get_string_field("VpiValue"));
            let r = ps
                .get_ref_field("Right_range")
                .and_then(|c| db.node(c).get_string_field("VpiValue"));
            assert_eq!(l, Some("UINT:31"));
            assert_eq!(r, Some("UINT:24"));
            saw_asc_slice = true;
        }
    }
    assert!(saw_asc_slice, "expected asc_p[0] PartSelect [31:24]");

    // Verify case (...) inside has VpiCaseType == VPI_CASE_INSIDE
    let cases: Vec<_> = db
        .all_nodes()
        .iter()
        .filter(|n| n.object_type() == UhdmObjectType::CaseStmt)
        .collect();
    assert_eq!(cases.len(), 1);
    assert_eq!(
        cases[0].get_int_field("VpiCaseType"),
        Some(VPI_CASE_INSIDE as i64)
    );
}

#[test]
fn uhdm_packed_struct_array_large_struct_and_bits_indexed_select() {
    let src = r#"
package parity_pkg;
    typedef struct packed {
        int unsigned exp_bits;
        int unsigned man_bits;
    } enc_t;

    localparam enc_t [0:1] ENCS = '{ '{8, 23}, '{11, 52} };

    function automatic int unsigned enc_w(input int unsigned idx);
        return ENCS[idx].exp_bits + ENCS[idx].man_bits + 1;
    endfunction

    typedef struct packed {
        logic [63:0][63:0] big_arr; // 4096 bits
        bit                en_flag;
        int unsigned       hi_idx;
        int unsigned       lo_idx;
    } big_cfg_t;

    localparam big_cfg_t BIG_ZERO = big_cfg_t'(0);
endpackage

module parity_top #(
    parameter parity_pkg::big_cfg_t CFG = parity_pkg::BIG_ZERO,
    parameter int PAT = 8'b0000_0101,
    localparam int WIDTH = parity_pkg::enc_w(1),
    localparam int PBITS = $bits(PAT),
    localparam int SLICE_BITS = $bits(PAT[2:0])
) (
    input  logic [WIDTH-1:0]  fp_in,
    input  logic [31:0]       bus_in,
    output logic [PBITS-1:0]  pat_out,
    output logic              flag_out,
    output logic [7:0]        slice_out
);
    localparam logic [15:0] IND = 16'h0201;
    assign pat_out = PBITS'(SLICE_BITS);
    always_comb begin
        if (CFG.en_flag)
            flag_out = 1'b1;
        else
            flag_out = 1'b0;
    end
    assign slice_out = bus_in[IND[0*8 +: 8]*8 +: 8];
endmodule
"#;
    let tree = SyntaxTree::from_text(src);
    assert!(
        tree.diagnostics().is_empty(),
        "unexpected diagnostics: {:?}",
        tree.diagnostics()
    );
    let mut opts = ElaborationOptions::new();
    opts.top_module = "parity_top".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    assert!(
        db.elaboration_errors().is_empty(),
        "unexpected elaboration errors: {:?}",
        db.elaboration_errors()
    );
    let top_id = db.node(db.designs()[0]).many(UHDM_TOP_MODULES)[0];
    let top = db.node(top_id);

    let mut params = std::collections::HashMap::new();
    for &paid in top.get_list_field("Param_assigns") {
        let pan = db.node(paid);
        if let (Some(l), Some(r)) = (pan.get_ref_field("Lhs"), pan.get_ref_field("Rhs")) {
            if let (Some(k), Some(v)) = (
                db.node(l).get_string_field("VpiName"),
                db.node(r).get_string_field("VpiValue"),
            ) {
                params.insert(k.to_string(), v.to_string());
            }
        }
    }
    assert_eq!(params.get("WIDTH").map(String::as_str), Some("INT:64"));
    assert_eq!(params.get("PBITS").map(String::as_str), Some("INT:32"));
    assert_eq!(params.get("SLICE_BITS").map(String::as_str), Some("INT:3"));

    let mut fp_w = None;
    for &vid in top.get_list_field("Variables") {
        let vn = db.node(vid);
        if vn.get_string_field("VpiName") == Some("fp_in") {
            fp_w = vn.get_int_field("VpiSize");
        }
    }
    assert_eq!(fp_w, Some(64), "expected fp_in to have width 64 from ENCS[1]");

    let ips_nodes: Vec<_> = db
        .all_nodes()
        .iter()
        .filter(|n| n.object_type() == UhdmObjectType::IndexedPartSelect)
        .collect();
    assert!(!ips_nodes.is_empty(), "expected IndexedPartSelect node");
    let base_node = ips_nodes[0].get_ref_field("Base_expr").expect("Base_expr");
    assert_eq!(
        db.node(base_node).object_type(),
        UhdmObjectType::Constant,
        "expected constant-folded IndexedPartSelect Base_expr"
    );
}

#[test]
fn uhdm_typedef_cast_width_and_default_clocking_disable() {
    let src = r#"
package cast_pkg;
    typedef enum logic [11:0] { CSR_MSTATUS = 12'h300 } csr_e;
endpackage

module sva_cast_top (
    input logic clk,
    input logic rstn,
    input logic [31:0] instr,
    input logic req,
    input logic gnt,
    output logic [6:0] op_out,
    output logic [11:0] csr_out
);
    typedef enum logic [6:0] { OP_LUI = 7'h37 } op_e;
    assign op_out = op_e'(instr[6:0]);
    assign csr_out = cast_pkg::csr_e'(instr[31:20]);

    default clocking cb @(posedge clk); endclocking
    default disable iff (!rstn);

    a_inherit: assert property (req |-> gnt);
    a_override: assert property (@(negedge clk) disable iff (0) !rstn |=> !req);
endmodule
"#;
    let tree = SyntaxTree::from_text(src);
    assert!(
        tree.diagnostics().is_empty(),
        "unexpected diagnostics: {:?}",
        tree.diagnostics()
    );
    let mut opts = ElaborationOptions::new();
    opts.top_module = "sva_cast_top".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    assert!(
        db.elaboration_errors().is_empty(),
        "unexpected elaboration errors: {:?}",
        db.elaboration_errors()
    );

    let mut cast_sizes: Vec<i64> = db
        .all_nodes()
        .iter()
        .filter(|n| {
            n.object_type() == UhdmObjectType::Operation
                && n.get_int_field("VpiOpType") == Some(VPI_CAST_OP as i64)
        })
        .filter_map(|n| n.get_int_field("VpiSize"))
        .collect();
    cast_sizes.sort();
    assert_eq!(cast_sizes, vec![7, 12]);

    let top_id = db.node(db.designs()[0]).many(UHDM_TOP_MODULES)[0];
    let assertions = db.node(top_id).get_list_field("Assertions");
    assert_eq!(assertions.len(), 2);
    let mut checked_inherit = false;
    let mut checked_override = false;
    for &aid in assertions {
        let an = db.node(aid);
        let pspec_id = an.get_ref_field("VpiProperty").expect("VpiProperty");
        let ps = db.node(pspec_id);
        let clk_ev = ps.get_ref_field("VpiClockingEvent").expect("VpiClockingEvent");
        let dis_cond = ps.get_ref_field("VpiDisableCondition").expect("VpiDisableCondition");
        let cond_node = db.node(clk_ev).get_ref_field("VpiCondition").expect("VpiCondition");
        let edge_op = db.node(cond_node).get_int_field("VpiOpType");
        match an.get_string_field("VpiName") {
            Some("a_inherit") => {
                assert_eq!(edge_op, Some(VPI_POSEDGE_OP as i64));
                assert_ne!(db.node(dis_cond).object_type(), UhdmObjectType::Constant);
                checked_inherit = true;
            }
            Some("a_override") => {
                assert_eq!(edge_op, Some(VPI_NEGEDGE_OP as i64));
                assert_eq!(db.node(dis_cond).object_type(), UhdmObjectType::Constant);
                checked_override = true;
            }
            other => panic!("unexpected assertion {other:?}"),
        }
    }
    assert!(checked_inherit && checked_override);
}

#[test]
fn uhdm_sva_parameterized_delay_bound_and_disable() {
    let src = r#"
package sva_param_pkg;
    property max_stall_p(valid, ready, max_stall);
        valid |-> ##[0:max_stall] ready;
    endproperty
endpackage

module sva_param_top #(parameter int MAX_S = 4) (
    input logic clk,
    input logic rstn,
    input logic valid,
    input logic ready
);
    import sva_param_pkg::*;
    default clocking cb @(posedge clk); endclocking
    default disable iff (!rstn);
    a_stall: assert property (max_stall_p(valid, ready, MAX_S));
endmodule
"#;
    let tree = SyntaxTree::from_text(src);
    assert!(
        tree.diagnostics().is_empty(),
        "unexpected diagnostics: {:?}",
        tree.diagnostics()
    );
    let mut opts = ElaborationOptions::new();
    opts.top_module = "sva_param_top".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    assert!(
        db.elaboration_errors().is_empty(),
        "unexpected elaboration errors: {:?}",
        db.elaboration_errors()
    );

    let top_id = db.node(db.designs()[0]).many(UHDM_TOP_MODULES)[0];
    let assertions = db.node(top_id).get_list_field("Assertions");
    assert_eq!(assertions.len(), 1);
    let ps_id = db.node(assertions[0]).get_ref_field("VpiProperty").expect("VpiProperty");
    let ps = db.node(ps_id);
    assert!(ps.get_ref_field("VpiClockingEvent").is_some(), "VpiClockingEvent");
    assert!(ps.get_ref_field("VpiDisableCondition").is_some(), "VpiDisableCondition");

    let mut found_max_s = false;
    for node in db.all_nodes() {
        if node.object_type() == UhdmObjectType::Range {
            if let Some(right_id) = node.get_ref_field("Right_expr") {
                let rn = db.node(right_id);
                if rn.object_type() == UhdmObjectType::RefObj
                    && rn.get_string_field("VpiName") == Some("MAX_S")
                {
                    let ag_id = rn.get_ref_field("Actual_group").expect("Actual_group");
                    let ag = db.node(ag_id);
                    assert_eq!(ag.object_type(), UhdmObjectType::Parameter);
                    assert_eq!(ag.get_string_field("VpiName"), Some("MAX_S"));
                    let expr_id = ag.get_ref_field("Expr").expect("Parameter Expr");
                    assert_eq!(db.node(expr_id).get_string_field("VpiValue"), Some("INT:4"));
                    found_max_s = true;
                }
            }
        }
    }
    assert!(found_max_s, "expected Range Right_expr RefObj MAX_S -> Parameter INT:4");
}

#[test]
fn uhdm_corpus_400_parity_regressions() {
    let src = r#"
typedef struct packed {
    logic select;
    logic [3:0] tag;
} pkt_t;

typedef struct packed {
    bit BUILD_AHB_LITE;
    int VAL;
} cfg_t;

typedef union packed {
    logic [11:0] address;
    logic [11:0] raw;
} csr_u_t;

typedef struct packed {
    pkt_t [3:0] pkts_q;
} csr_probe_t;

typedef struct packed {
    int unsigned w;
} sub_cfg_t;

typedef struct packed {
    int unsigned XLEN;
    sub_cfg_t    sub;
} full_cfg_t;

function automatic full_cfg_t build_cfg(cfg_t u);
    full_cfg_t cfg;
    cfg.XLEN = u.VAL;
    cfg.sub.w = u.BUILD_AHB_LITE ? 16 : 8;
    return cfg;
endfunction

function automatic logic [2:0] f_Enc8to3;
    input logic [7:0] Dec_value;
    logic [2:0] Enc_value;
    Enc_value[0] = Dec_value[1] | Dec_value[3] | Dec_value[5] | Dec_value[7];
    Enc_value[1] = Dec_value[2] | Dec_value[3] | Dec_value[6] | Dec_value[7];
    Enc_value[2] = Dec_value[4] | Dec_value[5] | Dec_value[6] | Dec_value[7];
    return Enc_value[2:0];
endfunction

module child_cfg #(
    parameter cfg_t cfg = '{BUILD_AHB_LITE: 1'b0, VAL: 1}
) (
    output logic ahb_en
);
    assign ahb_en = cfg.BUILD_AHB_LITE;
endmodule

module child_gen (
    output logic [3:0] o
);
    assign o = 4'hA;
endmodule

module parity400_top #(
    parameter int N_ZERO = 0,
    parameter cfg_t USER_CFG = '{BUILD_AHB_LITE: 1'b1, VAL: 64},
    parameter full_cfg_t BUILT_CFG = build_cfg(USER_CFG)
) (
    input  pkt_t [1:0] pkts,
    input  csr_u_t     csr_addr,
    input  csr_probe_t csr_probe,
    input  logic [7:0] dec_in,
    input  logic       sel,
    output logic       sel0_out,
    output logic [3:0] tag1_out,
    output logic [11:0] csr_addr_out,
    output logic [3:0] probe_tag_out,
    output logic [BUILT_CFG.XLEN-1:0] cfg_xlen_out,
    output logic [BUILT_CFG.sub.w-1:0] cfg_sub_out,
    output logic [7:0] mem_out,
    output logic [7:0] mem2_out,
    output logic       ahb_out,
    output logic [2:0] enc_out,
    output logic [3:0] gen_reg_out
);
    logic [1:0][7:0] mem_read[N_ZERO];
    logic [1:0][7:0] mem2[2];
    assign mem_out  = mem_read[sel][0];
    assign mem2_out = mem2[sel][sel];
    assign sel0_out = pkts[0].select;
    assign tag1_out = pkts[1].tag;
    assign csr_addr_out = csr_addr.address;
    assign probe_tag_out = csr_probe.pkts_q[2].tag;
    assign cfg_xlen_out = BUILT_CFG.XLEN;
    assign cfg_sub_out  = BUILT_CFG.sub.w;
    assign enc_out  = f_Enc8to3(dec_in);

    localparam cfg_t PARENT_CFG = '{BUILD_AHB_LITE: 1'b1, VAL: 7};
    child_cfg #(.cfg(PARENT_CFG)) u_child (.ahb_en(ahb_out));

    generate
        wire [3:0] gen_reg_w;
        if (1) begin
            child_gen u_gen (.o(gen_reg_w));
        end
    endgenerate
    logic [3:0][70:0] wb_dout_way_pre;
    always_comb begin
        wb_dout_way_pre[3:0] = '0;
        wb_dout_way_pre[2][70:0] |= 71'h5;
    end
    assign gen_reg_out = gen_reg_w;
endmodule
"#;
    let tree = SyntaxTree::from_text(src);
    assert!(
        tree.diagnostics().is_empty(),
        "unexpected diagnostics: {:?}",
        tree.diagnostics()
    );
    let mut opts = ElaborationOptions::new();
    opts.top_module = "parity400_top".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    assert!(
        db.elaboration_errors().is_empty(),
        "unexpected elaboration errors: {:?}",
        db.elaboration_errors()
    );
    let design = db.node(db.designs()[0]);

    // 4. Compilation-unit $unit function on Design.Task_funcs & bound on FuncCall
    let cu_funcs = design.get_list_field("Task_funcs");
    assert!(
        cu_funcs
            .iter()
            .any(|&fid| db.node(fid).get_string_field("VpiName") == Some("f_Enc8to3")),
        "expected $unit function f_Enc8to3 in Design.Task_funcs"
    );
    let enc_call = db
        .all_nodes()
        .iter()
        .find(|n| {
            n.object_type() == UhdmObjectType::FuncCall
                && n.get_string_field("VpiName") == Some("f_Enc8to3")
        })
        .expect("expected FuncCall f_Enc8to3");
    assert!(
        enc_call.get_ref_field("Function").is_some(),
        "expected f_Enc8to3 FuncCall.Function reference to be bound"
    );

    // 1. Zero-bound unpacked ArrayVar mem_read has non-empty Ranges [0:0]
    let mem_read = db
        .all_nodes()
        .iter()
        .find(|n| {
            n.object_type() == UhdmObjectType::ArrayVar
                && n.get_string_field("VpiName") == Some("mem_read")
        })
        .expect("expected ArrayVar mem_read");
    assert!(
        !mem_read.get_list_field("Ranges").is_empty(),
        "expected zero-bound ArrayVar mem_read to have Ranges"
    );

    // 1b. Unpacked array + 2D packed slice (const -> PartSelect(BitSelect(mem_read)), dynamic -> IndexedPartSelect(BitSelect(mem2)))
    assert!(
        db.all_nodes().iter().any(|n| {
            n.object_type() == UhdmObjectType::PartSelect
                && n.get_ref_field("Actual_group").is_some_and(|ag| {
                    let bs = db.node(ag);
                    bs.object_type() == UhdmObjectType::BitSelect
                        && bs.get_string_field("VpiName") == Some("mem_read")
                })
        }),
        "expected mem_read[sel][0] to lower to PartSelect wrapping BitSelect(mem_read)"
    );
    assert!(
        db.all_nodes().iter().any(|n| {
            n.object_type() == UhdmObjectType::IndexedPartSelect
                && n.get_ref_field("Actual_group").is_some_and(|ag| {
                    let bs = db.node(ag);
                    bs.object_type() == UhdmObjectType::BitSelect
                        && bs.get_string_field("VpiName") == Some("mem2")
                })
        }),
        "expected mem2[sel][sel] to lower to IndexedPartSelect wrapping BitSelect(mem2)"
    );

    // 2. Packed-array-of-struct member access resolves to PartSelect (not bare RefObj "select" / "")
    for n in db.all_nodes() {
        if n.object_type() == UhdmObjectType::RefObj {
            let nm = n.get_string_field("VpiName").unwrap_or("");
            assert_ne!(nm, "", "unexpected empty VpiName RefObj");
            assert_ne!(nm, "select", "pkts[0].select should lower to PartSelect, not RefObj");
            assert_ne!(nm, "tag", "pkts[1].tag and pkts_q[2].tag should lower to PartSelect, not RefObj");
        }
        if n.object_type() == UhdmObjectType::HierPath {
            let nm = n.get_string_field("VpiName").unwrap_or("");
            assert_ne!(nm, "cfg.BUILD_AHB_LITE", "expected overridden cfg.BUILD_AHB_LITE to fold to constant");
        }
    }
    let has_probe_elem2_ps = db.all_nodes().iter().any(|n| {
        if n.object_type() != UhdmObjectType::PartSelect {
            return false;
        }
        let lr = n.get_ref_field("Left_range").and_then(|r| db.node(r).get_string_field("VpiValue"));
        let rr = n.get_ref_field("Right_range").and_then(|r| db.node(r).get_string_field("VpiValue"));
        lr == Some("UINT:14") && rr == Some("UINT:10")
    });
    assert!(has_probe_elem2_ps, "expected csr_probe.pkts_q[2] to slice [14:10] PartSelect");
    let has_union_addr_hp = db.all_nodes().iter().any(|n| {
        if n.object_type() != UhdmObjectType::HierPath {
            return false;
        }
        let elems = n.get_list_field("Path_elems");
        elems.len() == 2
            && db.node(elems[0]).get_string_field("VpiName") == Some("csr_addr")
            && db.node(elems[1]).get_string_field("VpiName") == Some("address")
            && db.node(elems[1]).get_ref_field("Actual_group").is_some()
    });
    assert!(has_union_addr_hp, "expected csr_addr.address packed union HierPath with bound member TypespecMember");

    // 5. Declarations directly inside GenerateRegion (generate ... endgenerate) belong to enclosing module
    let top_mod = db.node(design.get_list_field("TopModules")[0]);
    let has_gen_net = top_mod.get_list_field("Nets").iter().any(|&nid| {
        let nn = db.node(nid);
        nn.get_string_field("VpiName") == Some("gen_reg_w")
            && nn.get_int_field("VpiSize") == Some(4)
    });
    assert!(has_gen_net, "expected GenerateRegion net gen_reg_w on top module Nets with size 4");
    for n in db.all_nodes() {
        if n.object_type() == UhdmObjectType::RefObj
            && n.get_string_field("VpiName") == Some("gen_reg_w")
        {
            assert!(n.get_ref_field("Actual_group").is_some(), "expected gen_reg_w RefObj bound");
        }
    }
    let has_cfg_xlen_port = top_mod.get_list_field("Ports").iter().any(|&pid| {
        let pn = db.node(pid);
        pn.get_string_field("VpiName") == Some("cfg_xlen_out")
            && pn.get_ref_field("Typespec").map(|ts| db.node(ts).get_int_field("VpiSize")).flatten() == Some(64)
            || (pn.get_string_field("VpiName") == Some("cfg_xlen_out")
                && top_mod.get_list_field("Variables").iter().any(|&vid| {
                    db.node(vid).get_string_field("VpiName") == Some("cfg_xlen_out")
                        && db.node(vid).get_int_field("VpiSize") == Some(64)
                }))
    });
    let cfg_xlen_var_ok = db.all_nodes().iter().any(|n| {
        n.object_type() == UhdmObjectType::LogicVar
            && n.get_string_field("VpiName") == Some("cfg_xlen_out")
            && n.get_int_field("VpiSize") == Some(64)
    });
    let cfg_sub_var_ok = db.all_nodes().iter().any(|n| {
        n.object_type() == UhdmObjectType::LogicVar
            && n.get_string_field("VpiName") == Some("cfg_sub_out")
            && n.get_int_field("VpiSize") == Some(16)
    });
    assert!(has_cfg_xlen_port && cfg_xlen_var_ok, "expected BUILT_CFG.XLEN == 64 on cfg_xlen_out");
    assert!(cfg_sub_var_ok, "expected BUILT_CFG.sub.w == 16 on cfg_sub_out");
    let has_wb_scaled_ps = db.all_nodes().iter().any(|n| {
        n.object_type() == UhdmObjectType::PartSelect
            && n.get_string_field("VpiName") == Some("wb_dout_way_pre")
            && n.get_ref_field("Left_range").and_then(|r| db.node(r).get_string_field("VpiValue")) == Some("UINT:283")
            && n.get_ref_field("Right_range").and_then(|r| db.node(r).get_string_field("VpiValue")) == Some("UINT:0")
    });
    assert!(has_wb_scaled_ps, "expected wb_dout_way_pre[3:0] to scale to PartSelect [283:0]");
}

#[test]
fn negative_index_roundtrip() {
    let tree = parse_ok("module top; logic [-1:-6] bits; initial bits[-5]=1; endmodule");
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    assert!(db.elaboration_errors().is_empty());
    let graph = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let selects: Vec<_> = graph.all_nodes().into_iter()
        .filter(|n| n.object_type() == UhdmObjectType::BitSelect).collect();
    assert_eq!(selects.len(), 1);
    let index = graph.node(selects[0].get_ref_field("VpiIndex").expect("index"));
    assert_eq!(index.get_string_field("VpiValue"), Some("INT:-5"));
}

#[test]

fn formal_defaults_roundtrip() {
    let tree = parse_ok("module top; function int f(int a, int b=42, int c=0); return a+b+c; endfunction endmodule");
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    assert!(db.elaboration_errors().is_empty());
    let graph = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let mut count = 0;
    for io in graph.all_nodes() {
        if io.object_type() == UhdmObjectType::IoDecl {
            count += 1;
            assert_eq!(io.get_ref_field("Expr").is_some(), io.get_string_field("VpiName") != Some("a"));
        }
    }
    assert_eq!(count, 3);
}

#[test]
fn explicit_field() {
    let tree=parse_ok("class E; int x; endclass module t; E e; int x,ok; initial ok=e.randomize(x) with { x>3 && x<22; }; endmodule");
    let wrong=parse_ok("class E; int x; endclass module t; E e; int x,ok; initial ok=e.randomize(x) with { x>3 && x<8'dx; }; endmodule");
    let bad=UhdmElaborator::elaborate(&[&wrong],&ElaborationOptions::new());
    assert!(bad.elaboration_errors().iter().any(|e| e.contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT")));
    let db=UhdmElaborator::elaborate(&[&tree],&ElaborationOptions::new());
    let g=UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let call=g.all_nodes().into_iter().find(|n| n.object_type()==UhdmObjectType::MethodFuncCall).unwrap();
    let block=g.node(call.get_ref_field("With").unwrap());
    assert_eq!(g.node(block.get_list_field("Attributes")[0]).get_string(VPI_NAME),Some("vfe.object.field.1"));
    let ops=block.get_list_field("Constraint_items");
    assert_eq!(ops.len(),2);
    let pair=g.node(ops[0]).get_list_field("Operands");
    assert_eq!(g.node(pair[0]).get_string(VPI_NAME),Some("x"));
    assert_eq!(g.node(pair[0]).get_ref_field("Actual_group"),None);
    assert_eq!(g.node(pair[1]).get_string_field("VpiValue"),Some("INT:3"));
    assert_eq!(g.node(pair[1]).get_int_field("VpiSize"),Some(32));
    assert_eq!(g.node(g.node(ops[1]).get_list_field("Operands")[0]).get_string(VPI_NAME),Some("x"));
}

#[test]
fn decimal_exclusion() {
    let tree=parse_ok("class E; rand int x,y,z; endclass module t; E e; int y,ok; initial ok=e.randomize() with { x!=1000; x==1; }; endmodule");
    let wrong=parse_ok("class E; rand int x,y,z; endclass module t; E e; int y,ok; initial ok=e.randomize() with { x!=1000; soft x==1; }; endmodule");
    let bad=UhdmElaborator::elaborate(&[&wrong],&ElaborationOptions::new());
    assert!(bad.elaboration_errors().iter().any(|e| e.contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT")));
    let db=UhdmElaborator::elaborate(&[&tree],&ElaborationOptions::new());
    let g=UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let call=g.all_nodes().into_iter().find(|n| n.object_type()==UhdmObjectType::MethodFuncCall).unwrap();
    let block=g.node(call.get_ref_field("With").unwrap());
    assert_eq!(g.node(block.get_list_field("Attributes")[0]).get_string(VPI_NAME),Some("vfe.hard_intervals.4"));
    let ops=block.get_list_field("Constraint_items");
    assert_eq!(ops.len(),2);
    let pair=g.node(ops[0]).get_list_field("Operands");
    assert_eq!(g.node(pair[0]).get_string(VPI_NAME),Some("x"));
    assert_eq!(g.node(pair[0]).get_ref_field("Actual_group"),None);
    assert_eq!(g.node(pair[1]).get_string_field("VpiValue"),Some("INT:1000"));
    assert_eq!(g.node(pair[1]).get_int_field("VpiSize"),Some(32));
    assert_eq!(g.node(g.node(ops[1]).get_list_field("Operands")[0]).get_string(VPI_NAME),Some("x"));
}

#[test]
fn field_order() {
    let tree=parse_ok("class E; rand int x,y,z; endclass module t; E e; int y,ok; initial ok=e.randomize() with { x<y; y>z; }; endmodule");
    let wrong=parse_ok("class E; rand int x,y,z; endclass module t; E e; int y,ok; initial ok=e.randomize() with { x<y; y>8'dx; }; endmodule");
    let bad=UhdmElaborator::elaborate(&[&wrong],&ElaborationOptions::new());
    assert!(bad.elaboration_errors().iter().any(|e| e.contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT")));
    let db=UhdmElaborator::elaborate(&[&tree],&ElaborationOptions::new());
    let g=UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let call=g.all_nodes().into_iter().find(|n| n.object_type()==UhdmObjectType::MethodFuncCall).unwrap();
    let block=g.node(call.get_ref_field("With").unwrap());
    assert_eq!(g.node(block.get_list_field("Attributes")[0]).get_string(VPI_NAME),Some("vfe.field_order.1"));
    let ops=block.get_list_field("Constraint_items");
    assert_eq!(ops.len(),2);
    let pair=g.node(ops[0]).get_list_field("Operands");
    assert_eq!(g.node(pair[0]).get_string(VPI_NAME),Some("x"));
    assert_eq!(g.node(pair[0]).get_ref_field("Actual_group"),None);
    assert_eq!(g.node(pair[1]).get_string(VPI_NAME),Some("y"));
    assert_eq!(g.node(pair[1]).get_ref_field("Actual_group"),None);
    assert_eq!(g.node(g.node(ops[1]).get_list_field("Operands")[0]).get_string(VPI_NAME),Some("y"));
}

#[test]
fn receiver_bounds() {
    let tree=parse_ok("class E; rand bit [7:0] x,y; endclass module t; E e; int ok; initial ok=e.randomize() with { this.x>8'd3; y<8'd22; }; endmodule");
    let wrong=parse_ok("class E; rand bit [7:0] x,y; endclass module t; E e; int ok; initial ok=e.randomize() with { this.x>8'dx; y<8'd22; }; endmodule");
    let bad=UhdmElaborator::elaborate(&[&wrong],&ElaborationOptions::new());
    assert!(bad.elaboration_errors().iter().any(|e| e.contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT")));
    let db=UhdmElaborator::elaborate(&[&tree],&ElaborationOptions::new());
    let g=UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let call=g.all_nodes().into_iter().find(|n| n.object_type()==UhdmObjectType::MethodFuncCall).unwrap();
    let block=g.node(call.get_ref_field("With").unwrap());
    assert_eq!(g.node(block.get_list_field("Attributes")[0]).get_string(VPI_NAME),Some("vfe.hard_intervals.4"));
    let ops=block.get_list_field("Constraint_items");
    assert_eq!(ops.len(),2);
    let pair=g.node(ops[0]).get_list_field("Operands");
    assert_eq!(g.node(pair[0]).get_string(VPI_NAME),Some("x"));
    assert_eq!(g.node(pair[0]).get_ref_field("Actual_group"),None);
    assert_eq!(g.node(pair[1]).get_string_field("VpiValue"),Some("UINT:3"));
    assert_eq!(g.node(pair[1]).get_int_field("VpiSize"),Some(8));
    assert_eq!(g.node(g.node(ops[1]).get_list_field("Operands")[0]).get_string(VPI_NAME),Some("y"));
}

#[test]
fn handle_slot() {
    let tree=parse_ok("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b[2]; int i,j,ok; initial ok=b[i].randomize() with { b[i].items[1].x>8'd3; items[1].x<22; }; endmodule");
    let wrong=parse_ok("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b[2]; int i,j,ok; initial ok=b[i].randomize() with { b[j].items[1].x>8'd3; items[1].x<22; }; endmodule");
    let bad=UhdmElaborator::elaborate(&[&wrong],&ElaborationOptions::new());
    assert!(bad.elaboration_errors().iter().any(|e| e.contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT")));
    let db=UhdmElaborator::elaborate(&[&tree],&ElaborationOptions::new());
    let g=UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let call=g.all_nodes().into_iter().find(|n| n.object_type()==UhdmObjectType::MethodFuncCall).unwrap();
    let block=g.node(call.get_ref_field("With").unwrap());
    assert_eq!(g.node(block.get_list_field("Attributes")[0]).get_string(VPI_NAME),Some("vfe.handle_slot.1"));
    let ops=block.get_list_field("Constraint_items");
    assert_eq!(ops.len(),2);
    let pair=g.node(ops[0]).get_list_field("Operands");
    let lhs=g.node(pair[0]).get_list_field("Path_elems");
    assert_eq!(lhs.len(),2);
    assert_eq!(g.node(lhs[0]).get_string(VPI_NAME),Some("items"));
    assert_eq!(g.node(g.node(lhs[0]).get_ref_field("VpiIndex").unwrap()).get_string_field("VpiValue"),Some("INT:1"));
    assert_eq!(g.node(lhs[1]).get_string(VPI_NAME),Some("x"));
    assert_eq!(g.node(pair[1]).get_int_field("VpiSize"),Some(8));
}

#[test]
fn handle_foreach() {
    let tree=parse_ok("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b; int ok; initial ok=b.randomize() with { foreach (items[i]) { items[i].x>3; items[i].x<22; } }; endmodule");
    let wrong=parse_ok("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b; int ok; initial ok=b.randomize() with { foreach (items[i]) { items[i].x>3; items[j].x<22; } }; endmodule");
    let bad=UhdmElaborator::elaborate(&[&wrong],&ElaborationOptions::new());
    assert!(bad.elaboration_errors().iter().any(|e| e.contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT")));
    let db=UhdmElaborator::elaborate(&[&tree],&ElaborationOptions::new());
    let g=UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let call=g.all_nodes().into_iter().find(|n| n.object_type()==UhdmObjectType::MethodFuncCall).unwrap();
    let block=g.node(call.get_ref_field("With").unwrap());
    assert_eq!(g.node(block.get_list_field("Attributes")[0]).get_string(VPI_NAME),Some("vfe.handle_foreach.1"));
    let loop_node=g.node(block.get_list_field("Constraint_items")[0]);
    assert_eq!(loop_node.object_type(),UhdmObjectType::ConstrForeach);
    assert_eq!(g.node(loop_node.get_ref_field("Variable").unwrap()).get_string(VPI_NAME),Some("items"));
    assert_eq!(g.node(loop_node.get_list_field("VpiLoopVars")[0]).get_string(VPI_NAME),Some("i"));
    let ops=loop_node.get_list_field("Constraint_exprs");
    assert_eq!(ops.len(),2);
    assert_eq!(g.node(g.node(ops[0]).get_list_field("Operands")[0]).get_string(VPI_NAME),Some("x"));
    assert_eq!(g.node(g.node(ops[1]).get_list_field("Operands")[1]).get_string_field("VpiValue"),Some("INT:22"));
}

#[test]

fn object_path_inputs() {
    let tree=parse_ok("class B; rand int x,sel; int wanted; endclass class A; B b; endclass module t; A a; int wanted,ok; initial begin ok=a.b.randomize() with { a.b.x<3; }; ok=a.b.randomize() with { x==local::wanted; }; ok=a.b.randomize() with { x==wanted; }; ok=a.b.randomize() with { if (a.b.sel==1) a.b.x==local::wanted; }; ok=a.b.randomize() with { if (sel==2) x==wanted; }; ok=a.b.randomize() with { if (wanted==97) x==11; }; end endmodule");
    let other=parse_ok("class B; rand int x; endclass class A; B b; endclass module t; A a,other; int ok; initial ok=a.b.randomize() with { other.b.x<3; }; endmodule");
    let bad=UhdmElaborator::elaborate(&[&other],&ElaborationOptions::new());
    assert!(bad.elaboration_errors().iter().any(|e| e.contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT")));
    let db=UhdmElaborator::elaborate(&[&tree],&ElaborationOptions::new());
    let g=UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let calls:Vec<_>=g.all_nodes().into_iter().filter(|n| n.object_type()==UhdmObjectType::MethodFuncCall).collect();
    assert_eq!(calls.len(),6);
    for (i,call) in calls.iter().enumerate().skip(3) {
        let block=g.node(call.get_ref_field("With").unwrap());
        assert_eq!(g.node(block.get_list_field("Attributes")[0]).get_string(VPI_NAME),Some("vfe.hard_intervals.8"));
        let items=block.get_list_field("Constraint_items");
        assert_eq!(items.len(),2);
        let guard=g.node(items[0]).get_list_field("Operands");
        let rhs=g.node(g.node(items[1]).get_list_field("Operands")[1]);
        if i==3 {
            let path=g.node(guard[0]).get_list_field("Path_elems");
            let root=g.node(g.node(call.get_ref_field("Prefix").unwrap()).get_list_field("Path_elems")[0]);
            assert_eq!(path.len(),3);
            assert_eq!(g.node(path[2]).get_string(VPI_NAME),Some("sel"));
            let decl=g.node(path[0]).get_ref_field("Actual_group").unwrap();
            assert_eq!(root.get_ref_field("Actual_group"),Some(decl));
        } else {
            assert_eq!(g.node(guard[0]).get_string(VPI_NAME),Some(if i==4 {"sel"} else {"wanted"}));
        }
        assert_eq!(rhs.get_ref_field("Actual_group").is_some(),i==3);
    }
    for (i,call) in calls.iter().enumerate().take(3) {
        let block=g.node(call.get_ref_field("With").unwrap());
        assert_eq!(g.node(block.get_list_field("Attributes")[0]).get_string(VPI_NAME),Some("vfe.hard_intervals.7"));
        let operands=g.node(block.get_list_field("Constraint_items")[0]).get_list_field("Operands");
        let prefix=g.node(call.get_ref_field("Prefix").unwrap()).get_list_field("Path_elems");
        assert_eq!(prefix.len(),2);
        assert_eq!(g.node(prefix[1]).get_string(VPI_NAME),Some("b"));
        if i==0 {
            let path=g.node(operands[0]).get_list_field("Path_elems");
            assert_eq!(path.len(),3);
            assert_eq!(g.node(path[2]).get_string(VPI_NAME),Some("x"));
            let decl=g.node(prefix[0]).get_ref_field("Actual_group").unwrap();
            assert_eq!(g.node(path[0]).get_ref_field("Actual_group"),Some(decl));
        } else {
            assert_eq!(g.node(operands[1]).get_string(VPI_NAME),Some("wanted"));
            assert_eq!(g.node(operands[1]).get_ref_field("Actual_group").is_some(),i==1);
        }
    }
}

#[test]

fn guarded_scope_draws() {
    let tree=parse_ok("class C; static int n; endclass class B; C q[$]; endclass module t; B b; int i,a,ok; initial ok=std::randomize(a) with { if (b.q[i].n>1) { a inside {[0:(b.q[i].n-1)]}; a!=0; } }; endmodule");
    let db=UhdmElaborator::elaborate(&[&tree],&ElaborationOptions::new());
    let g=UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let call=g.all_nodes().into_iter().find(|n| n.object_type()==UhdmObjectType::MethodFuncCall).unwrap();
    assert_eq!(call.get_string(VPI_NAME),Some("vfe.std.guarded.1"));
    assert_eq!(g.node(call.get_ref_field("Prefix").unwrap()).get_string(VPI_NAME),Some("a"));
    let args=call.get_list_field("Tf_call_args");
    assert_eq!(args.len(),1);
    assert_eq!(g.node(args[0]).get_int_field("VpiOpType"),Some(VPI_GT_OP as i64));
    let terms=g.node(call.get_ref_field("With").unwrap()).get_list_field("Constraint_items");
    assert_eq!(terms.len(),2);
    assert_eq!(g.node(terms[0]).get_int_field("VpiOpType"),Some(VPI_LOG_AND_OP as i64));
    assert_eq!(g.node(terms[1]).get_int_field("VpiOpType"),Some(VPI_NEQ_OP as i64));
    let member=g.node(g.node(args[0]).get_list_field("Operands")[0]);
    let path=member.get_list_field("Path_elems");
    assert_eq!(path.len(),2);
    assert_eq!(g.node(path[1]).get_string(VPI_NAME),Some("n"));
    let selected=g.node(path[0]);
    assert_eq!(selected.object_type(),UhdmObjectType::BitSelect);
    let idx=g.node(selected.get_ref_field("VpiIndex").unwrap());
    assert_eq!(idx.get_string(VPI_NAME),Some("i"));
    assert!(idx.get_ref_field("Actual_group").is_some());
    let base=g.node(selected.get_ref_field("Actual_group").unwrap());
    assert_eq!(g.node(base.get_list_field("Path_elems")[1]).get_string(VPI_NAME),Some("q"));
}

#[test]

fn joint_scope_draws() {
    let tree=parse_ok("class C; int n; endclass module t; int a, ok, lim; C c; initial ok=std::randomize(a,c.n) with { 2<a; a<lim; c.n==a+1; }; endmodule");
    let db=UhdmElaborator::elaborate(&[&tree],&ElaborationOptions::new());
    let g=UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let call=g.all_nodes().into_iter().find(|n| n.object_type()==UhdmObjectType::MethodFuncCall).unwrap();
    assert_eq!(call.get_string(VPI_NAME),Some("vfe.std.joint.1"));
    assert_eq!(g.node(call.get_ref_field("Prefix").unwrap()).get_string(VPI_NAME),Some("a"));
    let parts=g.node(call.get_list_field("Tf_call_args")[0]).get_list_field("Path_elems");
    assert_eq!(g.node(parts[1]).get_string(VPI_NAME),Some("n"));
    let terms=g.node(call.get_ref_field("With").unwrap()).get_list_field("Constraint_items");
    assert_eq!(terms.len(),3);
    let rhs=g.node(terms[2]).get_list_field("Operands")[1];
    assert_eq!(g.node(rhs).get_int_field("VpiOpType"),Some(VPI_ADD_OP as i64));
    for clause in ["std::randomize(a,a) with {a>2;}", "std::randomize(a,b) with {a>1; z==2;}",
                   "std::randomize(a,b) with {soft b>a;}"] {
        let tree=parse_ok(&("module t; int a,b,z; initial z=".to_string()+clause+"; endmodule"));
        let db=UhdmElaborator::elaborate(&[&tree],&ElaborationOptions::new());
        assert!(db.elaboration_errors().iter().any(|e| e.contains("VFE_UNSUPPORTED_SCOPE_RANDOMIZE")));
    }
}

#[test]

fn selected_dimensions() {
    let tree = parse_ok("module t; int cells[4:3][1:3]; int ok; initial ok=std::randomize(cells[4][2]) with {cells[4][2] inside {[7:9]};}; endmodule");
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let g = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let call = g.all_nodes().into_iter().find(|n| n.object_type()==UhdmObjectType::MethodFuncCall).unwrap();
    let prefix = g.node(call.get_ref_field("Prefix").unwrap());
    let axes = g.node(prefix.get_ref_field("Actual_group").unwrap()).get_list_field("Attributes");
    assert_eq!(axes.len(),2);
    assert_eq!(g.node(axes[0]).get_string(VPI_NAME),Some("vfe.fixed_axis.1"));
    assert_eq!(g.node(axes[0]).get_string_field("VpiValue"),Some("4:3"));
    assert_eq!(g.node(axes[1]).get_string_field("VpiValue"),Some("1:3"));
    assert_eq!(call.get_list_field("Tf_call_args").len(),2);
    let observer = parse_ok("class Leaf; int d[2]; endclass class Root; Leaf child; endclass module t; Root r; int ok; initial ok=r.randomize(child) with {child.d[1] inside {[2:6]};}; endmodule");
    let db = UhdmElaborator::elaborate(&[&observer], &ElaborationOptions::new());
    let check = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let guard = check.all_nodes().into_iter().find(|n| n.object_type()==UhdmObjectType::MethodFuncCall).unwrap();
    assert_eq!(guard.get_string(VPI_NAME),Some("vfe.object.selection.1"));
    let path = check.node(guard.get_ref_field("Prefix").unwrap());
    let parts: Vec<_> = path.get_list_field("Path_elems").iter().map(|p| check.node(*p).get_string(VPI_NAME).unwrap()).collect();
    assert_eq!(parts,["r","child","d"]);
    assert_eq!(guard.get_list_field("Tf_call_args").len(),1);
    let invalid = parse_ok("module t; const int a[2]='{1,2}; int ok; initial ok=std::randomize(a[1]) with {a[1] inside {[1:2]};}; endmodule");
    let db = UhdmElaborator::elaborate(&[&invalid], &ElaborationOptions::new());
    assert!(db.elaboration_errors().iter().any(|e| e.contains("VFE_UNSUPPORTED_SCOPE_RANDOMIZE")));
}

#[test]

fn selected_scope_draws() {
    let tree = parse_ok("class Box; int q[$]; int d[]; endclass module t; Box b; int a[4]; int x,i,ok; initial begin ok=std::randomize(a[i]) with {a[i] inside {[2:6]};}; ok=std::randomize(b.d[1]) with {b.d[1] inside {[4:8]};}; ok=std::randomize(x) with {x inside {b.q};}; end endmodule");
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    assert!(db.elaboration_errors().is_empty(), "{:?}", db.elaboration_errors());
    let g = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let mut count = 0;
    for call in g.all_nodes() {
        if call.object_type() != UhdmObjectType::MethodFuncCall { continue; }
        count += 1;
        assert_eq!(call.get_string(VPI_NAME), Some("vfe.std.randomize.2"));
        let p = call.get_ref_field("Prefix").unwrap();
        let path = g.node(p);
        let root = if path.object_type()==UhdmObjectType::HierPath { g.node(path.get_list_field("Path_elems")[0]) } else { path };
        let name = root.get_string(VPI_NAME).unwrap();
        assert_eq!(g.node(root.get_ref_field("Actual_group").unwrap()).get_string(VPI_NAME),Some(name));
        let block = g.node(call.get_ref_field("With").unwrap());
        let op = g.node(block.get_list_field("Constraint_items")[0]);
        assert_eq!(op.get_list_field("Operands")[0],p);
        assert_eq!(call.get_list_field("Tf_call_args").len(),usize::from(name!="x"));
        let rhs = g.node(op.get_list_field("Operands")[1]);
        if name=="x" {
            assert_eq!(g.node(rhs.get_list_field("Path_elems")[1]).get_string(VPI_NAME),Some("q"));
        } else {
            assert_eq!(g.node(rhs.get_ref_field("Right_expr").unwrap()).get_string_field("VpiValue"),Some(if name=="a" {"INT:6"} else {"INT:8"}));
        }
    }
    assert_eq!(count,3);
    for term in ["a[2] inside {[2:6]}", "a[i] inside {[8:2]}", "a[i] inside {missing.q}", "soft a[i] inside {[2:6]}"] {
        let tree = parse_ok(&("module t; int a[4]; int i,ok; initial ok=std::randomize(a[i]) with {".to_string()+term+";}; endmodule"));
        let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
        assert!(db.elaboration_errors().iter().any(|e| e.contains("VFE_UNSUPPORTED_SCOPE_RANDOMIZE")), "{term}");
    }
}

#[test]
fn packed_member_sign_survives_select_roundtrip() {
    let tree = parse_ok(r#"
module top;
  typedef struct packed { logic [3:0] a; logic signed [3:0] b; } pair;
  pair items[2];
  initial $display("%d %d", items[1].a, items[1].b);
endmodule
"#);
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    assert!(db.elaboration_errors().is_empty());
    let graph = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).expect("reload");
    let mut signs = Vec::new();
    for node in graph.all_nodes() {
        if node.object_type() != UhdmObjectType::PartSelect || !node.get_bool_field("VpiStructMember") {
            continue;
        }
        let reference = graph.node(node.get_ref_field("Typespec").expect("member type"));
        let ty = graph.node(reference.get_ref_field("Actual_typespec").expect("actual type"));
        signs.push(ty.get_bool_field("VpiSigned"));
    }
    signs.sort();
    assert_eq!(signs, [false, true]);
}

#[test]
fn uhdm_integration_suite_parity_regressions() {
    let src = r#"
package parity_util_pkg;
    parameter logic [3:0] MUBI_TRUE = 4'b1010;
    function automatic int unsigned idx_width(input int unsigned n);
        if (n > 32'd1) begin
            return unsigned'($clog2(n));
        end else begin
            return 32'd1;
        end
    endfunction
endpackage

module parity_imp_sub (
    input  logic a,
    output logic g
);
    assign g = a;
endmodule

module parity_int_top #(
    parameter int unsigned Width = 2,
    localparam int unsigned CntW = parity_util_pkg::idx_width(Width)
) (
    input  logic clk,
    input  logic a,
    input  logic b,
    output logic [CntW-1:0] cnt_o,
    output logic            imp_o,
    output logic            sel_out
);
    wire forward_sel = a & grant_valid;
    assign sel_out = forward_sel;

    parity_imp_sub u_sub (.a(a), .g(grant_valid));

    task empty_statement;
    endtask

    always @(posedge clk) begin
        empty_statement;
    end

    assign cnt_o = '0;
    assign imp_o = (a -> b) && (a <-> b);
endmodule
"#;
    let tree = SyntaxTree::from_text(src);
    assert!(tree.diagnostics().is_empty(), "diagnostics: {:?}", tree.diagnostics());
    let mut opts = ElaborationOptions::new();
    opts.top_module = "parity_int_top".to_string();
    opts.param_overrides.insert("Width".to_string(), 16);
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    assert!(db.elaboration_errors().is_empty(), "elab errors: {:?}", db.elaboration_errors());

    let top = db.node(db.node(db.designs()[0]).get_list_field("TopModules")[0]);
    let cnt_port = top
        .get_list_field("Ports")
        .iter()
        .copied()
        .find(|&p| db.node(p).get_string_field("VpiName") == Some("cnt_o"))
        .expect("cnt_o port");
    let lc = db.node(cnt_port).get_ref_field("Low_conn").expect("cnt_o Low_conn");
    let cnt_sig = db.node(lc).get_ref_field("Actual_group").unwrap_or(lc);
    assert_eq!(
        db.node(cnt_sig).get_int_field("VpiSize"),
        Some(4),
        "expected cnt_o width 4 for Width=16"
    );

    let has_imply = db.all_nodes().iter().any(|n| {
        n.object_type() == UhdmObjectType::Operation
            && n.get_int_field("VpiOpType") == Some(VPI_IMPLY_OP as i64)
    });
    let has_iff = db.all_nodes().iter().any(|n| {
        n.object_type() == UhdmObjectType::Operation
            && n.get_int_field("VpiOpType") == Some(VPI_IFF_OP as i64)
    });
    assert!(has_imply, "expected VPI_IMPLY_OP for (a -> b)");
    assert!(has_iff, "expected VPI_IFF_OP for (a <-> b)");

    assert!(
        top.get_list_field("Nets")
            .iter()
            .any(|&nid| db.node(nid).get_string_field("VpiName") == Some("grant_valid")),
        "expected implicit port net grant_valid in Nets"
    );
    let forward_ca = top
        .get_list_field("Cont_assigns")
        .iter()
        .map(|&cid| db.node(cid))
        .find(|ca| {
            ca.get_ref_field("Lhs")
                .is_some_and(|l| db.node(l).get_string_field("VpiName") == Some("forward_sel"))
        })
        .expect("ContAssign for forward_sel");
    let rhs = db.node(forward_ca.get_ref_field("Rhs").expect("forward_sel Rhs"));
    assert!(
        rhs.get_list_field("Operands").iter().any(|&op| {
            let on = db.node(op);
            on.object_type() == UhdmObjectType::RefObj
                && on.get_string_field("VpiName") == Some("grant_valid")
                && on.get_ref_field("Actual_group").is_some()
        }),
        "expected grant_valid RefObj in forward_sel Rhs to bind Actual_group"
    );

    for n in db.all_nodes() {
        if n.object_type() == UhdmObjectType::Begin {
            for &sid in n.get_list_field("Stmts") {
                assert_ne!(
                    db.node(sid).object_type(),
                    UhdmObjectType::RefObj,
                    "zero-arg task enable must not lower to bare RefObj stmt"
                );
            }
        }
    }

    let design = db.node(db.designs()[0]);
    let has_pkg_param = design.get_list_field("AllPackages").iter().any(|&pid| {
        db.node(pid).get_list_field("Parameters").iter().any(|&p| {
            let pn = db.node(p);
            pn.get_string_field("VpiName") == Some("MUBI_TRUE")
                && pn.get_int_field("VpiSize") == Some(4)
        })
    });
    assert!(has_pkg_param, "expected MUBI_TRUE Parameter (size 4) on Package node");
}

#[test]
fn driver_delay_slots() {
    let tree = SyntaxTree::from_text("module t; bit d; wire #3 n, m=d; assign #2 n=d; endmodule");
    assert!(tree.diagnostics().is_empty());
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    assert!(db.elaboration_errors().is_empty());
    let nets = db.all_nodes().iter().filter(|n| n.object_type() == UhdmObjectType::LogicNet)
        .flat_map(|n| n.get_list_field("Exprs"))
        .filter(|&&id| db.node(id).get_string_field("VpiDelay") == Some("#3")).count();
    let drivers = db.all_nodes().iter().filter(|n| n.object_type() == UhdmObjectType::ContAssign)
        .filter_map(|n| n.get_ref_field("Delay"))
        .filter(|&id| db.node(id).get_string_field("VpiDelay") == Some("#2")).count();
    assert_eq!((nets, drivers), (2, 1));
    let array = SyntaxTree::from_text("module t; wire [3:0] #5 n[2]; endmodule");
    let rejected = UhdmElaborator::elaborate(&[&array], &ElaborationOptions::new());
    assert!(rejected.elaboration_errors().iter().any(|e| e.contains("VFE_UNSUPPORTED_NET_DELAY")));
}

#[test]
fn uhdm_packed_union_localparam_regression() {
    let src = r#"
module union_lp_test (
    output logic [5:0] out_hi,
    output logic [5:0] out_lo,
    output logic [11:0] out_raw,
    output logic [3:0] out_ashr
);
    typedef struct packed {
        logic [5:0] hi;
        logic [5:0] lo;
    } pair_s;
    typedef union packed {
        pair_s s;
        logic [11:0] raw;
    } u_t;
    function automatic u_t fn_build(input logic [5:0] x, input logic [5:0] y);
        u_t tmp;
        tmp = '0;
        tmp.s.hi = x ^ y;
        tmp.s.lo = x + y;
        return tmp;
    endfunction
    localparam u_t LP_CFG = fn_build(6'd19, 6'd44);
    assign out_hi = LP_CFG.s.hi;
    assign out_lo = LP_CFG.s.lo;
    assign out_raw = LP_CFG.raw;
    assign out_ashr = $unsigned($signed(4'd12) >>> 2);
endmodule
"#;
    let tree = SyntaxTree::from_text(src);
    assert!(tree.diagnostics().is_empty(), "diagnostics: {:?}", tree.diagnostics());
    let mut opts = ElaborationOptions::new();
    opts.top_module = "union_lp_test".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    assert!(
        db.elaboration_errors().is_empty(),
        "errors: {:?}",
        db.elaboration_errors()
    );
    let top = db.all_nodes().iter().find(|n| {
        n.object_type() == UhdmObjectType::ModuleInst
            && n.get_string_field("VpiName") == Some("union_lp_test")
    }).expect("union_lp_test ModuleInst");

    let lp = top.get_list_field("Parameters").iter().map(|&p| db.node(p))
        .find(|p| p.get_string_field("VpiName") == Some("LP_CFG"))
        .expect("LP_CFG Parameter");
    assert_eq!(lp.get_int_field("VpiSize"), Some(12), "packed union LP_CFG must be 12 bits");

    for lhs_name in ["out_hi", "out_lo", "out_raw", "out_ashr"] {
        let ca = top.get_list_field("Cont_assigns").iter().map(|&cid| db.node(cid))
            .find(|c| c.get_ref_field("Lhs").is_some_and(|l| db.node(l).get_string_field("VpiName") == Some(lhs_name)))
            .expect(lhs_name);
        let rhs = db.node(ca.get_ref_field("Rhs").expect("Rhs"));
        assert_eq!(rhs.object_type(), UhdmObjectType::Constant, "{lhs_name} RHS must fold to Constant");
        if lhs_name == "out_raw" {
            assert_eq!(rhs.get_int_field("VpiSize"), Some(12));
            assert_eq!(rhs.get_string_field("VpiValue").map(|s| s.to_ascii_lowercase()).as_deref(), Some("hex:fff"));
        } else if lhs_name == "out_ashr" {
            assert_eq!(rhs.get_int_field("VpiSize"), Some(4));
            assert_eq!(rhs.get_string_field("VpiValue").map(|s| s.to_ascii_lowercase()).as_deref(), Some("hex:f"));
        } else {
            assert_eq!(rhs.get_int_field("VpiSize"), Some(6));
            assert_eq!(rhs.get_string_field("VpiValue").map(|s| s.to_ascii_lowercase()).as_deref(), Some("hex:3f"));
        }
    }
}

#[test]
fn uhdm_sv_tests_and_interface_array_regressions() {
    // 1. #160 bind inside regular top + implicit net, #437 implicit cont assign, #673 @(edge clk),
    //    #18/#22 package checker, #387 multi-token paste, #389 macro defining macro w/ newlines
    let src_misc = r#"
`define PASTE_M(ARG) \
    if (1) begin: size``ARG \
        assign var_``ARG = 1'b1; \
    end
`define DEF_M(x, y) \
    `ifndef x \
        `define x (y) \
    `endif
`DEF_M(BAZ_VAL,
    1 ?
        42 :
        7)

package chk_pkg;
    checker my_chk(a);
    endchecker
endpackage

module req_mod #(parameter int REQ_P);
    logic x;
endmodule

module baz_mod(input q);
endmodule

module n_mod #(parameter int f);
    logic thing;
endmodule

module misc_top;
    import chk_pkg::*;
    my_chk c1(1);

    localparam int j = 42;
    n_mod #(j + 5) n1();
    bind n_mod baz_mod bz(.q(b_imp));

    wire [3:0] aa = 4'd8, bb = 4'd5;
    assign imp_c = |(aa | bb);

    reg toggle = 0;
    wire clk = 0;
    always @(edge clk) toggle = ~toggle;

    logic var_4K;
    `PASTE_M(4K)
    localparam int baz_lp = `BAZ_VAL;
endmodule
"#;
    let t_misc = SyntaxTree::from_text(src_misc);
    assert!(t_misc.diagnostics().is_empty(), "diagnostics: {:?}", t_misc.diagnostics());
    let db_misc = UhdmElaborator::elaborate(&[&t_misc], &ElaborationOptions::new());
    assert!(db_misc.elaboration_errors().is_empty(), "errors: {:?}", db_misc.elaboration_errors());

    let top_mods: Vec<_> = db_misc.all_nodes().iter()
        .filter(|n| n.object_type() == UhdmObjectType::ModuleInst && n.get_bool_field("VpiTopModule"))
        .map(|n| n.get_string_field("VpiName").unwrap_or(""))
        .collect();
    assert_eq!(top_mods, vec!["misc_top"]);

    let top = db_misc.all_nodes().iter()
        .find(|n| n.object_type() == UhdmObjectType::ModuleInst && n.get_string_field("VpiName") == Some("misc_top"))
        .expect("misc_top");
    let has_imp_c = top.get_list_field("Nets").iter()
        .any(|&id| db_misc.node(id).get_string_field("VpiName") == Some("imp_c"));
    assert!(has_imp_c, "expected implicit net imp_c");
    let baz_lp = top.get_list_field("Parameters").iter().map(|&id| db_misc.node(id))
        .find(|p| p.get_string_field("VpiName") == Some("baz_lp"))
        .expect("baz_lp");
    assert_eq!(baz_lp.get_ref_field("Expr").and_then(|e| db_misc.node(e).get_string_field("VpiValue")), Some("INT:42"));

    let has_dual_edge = db_misc.all_nodes().iter().any(|n| {
        n.object_type() == UhdmObjectType::Operation
            && n.get_int_field("VpiOpType") == Some(VPI_EVENT_OR_OP as i64)
            && n.get_list_field("Operands").len() == 2
    });
    assert!(has_dual_edge, "expected always @(edge clk) to lower to EventOrOp(posedge, negedge)");

    // 2. #280 hierarchical interface param (forward ref), #281 non-ANSI interface ports, #179 remapped interface array
    let src_iface = r#"
interface intf_t #(parameter int P = 0);
    int val;
    modport mod(input val);
endinterface

module sub_wrap(input logic d);
    intf_t #(3) i1();
endmodule

module dut_hier(intf_t pi);
    localparam int LP_P = pi.P;
endmodule

module dut_na(x, y);
    intf_t x;
    localparam int LP_X = x.P;
    wire int w_y = y.val;
    intf_t.mod y;
endmodule

module sub_arr(intf_t iface [3:2]);
    assign iface[2].val = iface[3].val;
endmodule

interface mp_bus_if;
    logic clk;
    logic [7:0] data;
    modport data_only(output data);
endinterface

module mp_child(mp_bus_if bus);
    assign bus.data = 8'h55;
endmodule

module mp_parent(mp_bus_if.data_only bus);
    mp_child u_c(.bus(bus));
endmodule

module iface_top;
    dut_hier dh(sw.i1);
    sub_wrap sw(.d(1'b0));
    intf_t #(7) i_na();
    dut_na dna(i_na, i_na);
    intf_t arr_i[1:0]();
    sub_arr sa(arr_i);
    mp_bus_if mp_bus();
    mp_parent u_mp(.bus(mp_bus.data_only));
endmodule
"#;
    let t_if = SyntaxTree::from_text(src_iface);
    assert!(t_if.diagnostics().is_empty(), "iface diags: {:?}", t_if.diagnostics());
    let mut opts_if = ElaborationOptions::new();
    opts_if.top_module = "iface_top".to_string();
    let db_if = UhdmElaborator::elaborate(&[&t_if], &opts_if);
    assert!(db_if.elaboration_errors().is_empty(), "iface errors: {:?}", db_if.elaboration_errors());

    let dh = db_if.all_nodes().iter()
        .find(|n| n.object_type() == UhdmObjectType::ModuleInst && n.get_string_field("VpiName") == Some("dh"))
        .expect("dh");
    let lp_p = dh.get_list_field("Parameters").iter().map(|&id| db_if.node(id))
        .find(|p| p.get_string_field("VpiName") == Some("LP_P")).expect("LP_P");
    assert_eq!(lp_p.get_ref_field("Expr").and_then(|e| db_if.node(e).get_string_field("VpiValue")), Some("INT:3"));

    let dna = db_if.all_nodes().iter()
        .find(|n| n.object_type() == UhdmObjectType::ModuleInst && n.get_string_field("VpiName") == Some("dna"))
        .expect("dna");
    let lp_x = dna.get_list_field("Parameters").iter().map(|&id| db_if.node(id))
        .find(|p| p.get_string_field("VpiName") == Some("LP_X")).expect("LP_X");
    assert_eq!(lp_x.get_ref_field("Expr").and_then(|e| db_if.node(e).get_string_field("VpiValue")), Some("INT:7"));

    let sa = db_if.all_nodes().iter()
        .find(|n| n.object_type() == UhdmObjectType::ModuleInst && n.get_string_field("VpiName") == Some("sa"))
        .expect("sa");
    let p3_high = sa.get_list_field("Ports").iter().map(|&id| db_if.node(id))
        .find(|p| p.get_string_field("VpiName") == Some("iface[3].val"))
        .and_then(|p| p.get_ref_field("High_conn"))
        .and_then(|h| db_if.node(h).get_string_field("VpiFullName"));
    assert_eq!(p3_high, Some("arr_i[1].val"));

    let u_c = db_if.all_nodes().iter()
        .find(|n| n.object_type() == UhdmObjectType::ModuleInst && n.get_string_field("VpiName") == Some("u_c"))
        .expect("u_c");
    let uc_data_high = u_c.get_list_field("Ports").iter().map(|&id| db_if.node(id))
        .find(|p| p.get_string_field("VpiName") == Some("bus.data"))
        .and_then(|p| p.get_ref_field("High_conn"))
        .and_then(|h| db_if.node(h).get_string_field("VpiFullName"));
    let uc_clk_high = u_c.get_list_field("Ports").iter().map(|&id| db_if.node(id))
        .find(|p| p.get_string_field("VpiName") == Some("bus.clk"))
        .and_then(|p| p.get_ref_field("High_conn"));
    assert_eq!(uc_data_high, Some("bus.data"));
    assert_eq!(uc_clk_high, None);

    let src_fuzz_bugs = r#"
typedef struct packed { logic [3:0] hi; logic [3:0] lo; } fz_pair_t;
interface fz_if;
    logic [3:0] fwd;
    logic [3:0] rev;
endinterface
module fz_if_sub(fz_if bus [1:0]);
    assign bus[0].rev = bus[0].fwd;
    assign bus[1].rev = ~bus[1].fwd;
endmodule
module fz_leaf #(parameter int LW = 4, parameter int BIAS = 1) (
    input logic [LW-1:0] d_in,
    output logic [LW-1:0] d_out
);
    logic [LW-1:0] acc;
    always_comb begin
        acc = d_in;
        for (int i = 0; i < 2; i++) begin
            acc = acc ^ LW'(i + BIAS);
        end
        d_out = acc;
    end
endmodule
module fz_top(input logic [7:0] a, output logic [7:0] y, output logic [3:0] sy, output logic [3:0] iy);
    fz_pair_t ps_w;
    assign ps_w = a;
    assign sy = {<<{ps_w.hi}};
    for (genvar i = 0; i < 2; i++) begin : g
        fz_leaf #(.LW(4), .BIAS(i + 1)) u_leaf (.d_in(a[i*4 +: 4]), .d_out(y[i*4 +: 4]));
    end
    fz_if arr [1:0] ();
    assign arr[0].fwd = a[3:0];
    assign arr[1].fwd = a[7:4];
    fz_if_sub u_sub(.bus(arr));
    assign iy = arr[0].rev ^ arr[1].rev;
endmodule
"#;
    let t_fz = SyntaxTree::from_text(src_fuzz_bugs);
    assert!(t_fz.diagnostics().is_empty(), "fz diags: {:?}", t_fz.diagnostics());
    let mut opts_fz = ElaborationOptions::new();
    opts_fz.top_module = "fz_top".to_string();
    let db_fz = UhdmElaborator::elaborate(&[&t_fz], &opts_fz);
    assert!(db_fz.elaboration_errors().is_empty(), "fz errs: {:?}", db_fz.elaboration_errors());

    let fz_top = db_fz.all_nodes().iter()
        .find(|n| n.object_type() == UhdmObjectType::ModuleInst && n.get_string_field("VpiName") == Some("fz_top"))
        .expect("fz_top");
    assert!(
        !fz_top.get_list_field("Nets").iter().any(|&id| db_fz.node(id).get_string_field("VpiName") == Some("arr")),
        "interface array port connection must not create implicit 1-bit net 'arr'"
    );
    let sy_ca = fz_top.get_list_field("Cont_assigns").iter().map(|&id| db_fz.node(id))
        .find(|ca| ca.get_ref_field("Lhs").and_then(|l| db_fz.node(l).get_string_field("VpiName")) == Some("sy"))
        .expect("sy cont_assign");
    let sy_rhs = db_fz.node(sy_ca.get_ref_field("Rhs").expect("sy rhs"));
    assert_eq!(sy_rhs.object_type(), UhdmObjectType::Operation);
    assert_eq!(sy_rhs.get_list_field("Operands").len(), 4, "streaming {{<<{{ps_w.hi}}}} should expand to 4 1-bit slices");

    let has_loop_var_ref = db_fz.all_nodes().iter()
        .any(|n| n.object_type() == UhdmObjectType::RefObj && n.get_string_field("VpiName") == Some("i")
             && n.get_ref_field("Actual_group").is_some_and(|a| db_fz.node(a).object_type() == UhdmObjectType::IntVar));
    assert!(has_loop_var_ref, "expected child procedural for-loop variable 'i' not folded to outer genvar");
}








#[test]
fn uhdm_build_cache_hit_invalidation_and_parallel_hashing() {
    use std::collections::HashMap;
    use std::fs;
    use std::path::Path;
    use vfe::parsing::LanguageVersion;
    use vfe::syntax::ParseOptions;
    use vfe::text::SourceManager;
    use vfe::uhdm::build_cache::{self, UhdmCacheKey};

    assert_eq!(
        build_cache::sha256_hex(b"abc"),
        "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
    );
    assert_eq!(
        build_cache::sha256_hex(b""),
        "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
    );

    let dir = std::env::temp_dir().join(format!("vfe_cache_rs_{}", std::process::id()));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();
    struct Cleanup(std::path::PathBuf);
    impl Drop for Cleanup {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }
    let _cleanup = Cleanup(dir.clone());

    let top = dir.join("top.sv");
    let defs = dir.join("defs.svh");
    let out_path = dir.join("out.uhdm");
    let top_text = "`include \"defs.svh\"\nmodule ct(input logic [W-1:0] a, output logic [W-1:0] y);\n  assign y = a; // v1\nendmodule\n";
    fs::write(&top, top_text).unwrap();
    fs::write(&defs, "localparam W = 8;\n").unwrap();

    let make_key = |top_name: &str, defines: Vec<String>, prm: HashMap<String, i64>| UhdmCacheKey {
        top_module: top_name.to_string(),
        language_version: LanguageVersion::V1800_2017,
        single_unit: false,
        input_files: vec![top.to_string_lossy().into_owned()],
        include_dirs: vec![dir.to_string_lossy().into_owned()],
        predefines: defines,
        undefines: vec![],
        param_overrides: prm,
    };
    let key = || make_key("ct", vec![], HashMap::new());

    assert!(!build_cache::try_check_hit(&out_path, &key()), "cold must miss");

    let mut sm = SourceManager::new();
    sm.add_user_directories(&dir);
    let tree = vfe::syntax::SyntaxTree::from_file_with_options(
        &top,
        sm,
        ParseOptions::with_language_version(LanguageVersion::V1800_2017),
    )
    .expect("parse");
    let handle = build_cache::begin_hash_dependencies(tree.source_manager().loaded_file_paths());
    let mut eopts = ElaborationOptions::new();
    eopts.top_module = "ct".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &eopts);
    assert!(db.elaboration_errors().is_empty(), "{:?}", db.elaboration_errors());
    db.save(&out_path).expect("save");
    build_cache::save_manifest(&out_path, &key(), handle);

    assert!(build_cache::try_check_hit(&out_path, &key()), "warm must hit");

    // Same-size edit with preserved mtime must still miss (content hash, not metadata).
    let top_mtime = fs::metadata(&top).unwrap().modified().unwrap();
    let set_mtime = |p: &Path, t: std::time::SystemTime| {
        fs::File::options().write(true).open(p).unwrap().set_modified(t).unwrap();
    };
    fs::write(&top, top_text.replace("v1", "v2")).unwrap();
    set_mtime(&top, top_mtime);
    assert!(!build_cache::try_check_hit(&out_path, &key()), "same-size same-mtime edit must miss");
    fs::write(&top, top_text).unwrap();
    set_mtime(&top, top_mtime);
    assert!(build_cache::try_check_hit(&out_path, &key()), "restored top must hit");

    // Transitive include edit invalidates.
    fs::write(&defs, "localparam W = 9;\n").unwrap();
    assert!(!build_cache::try_check_hit(&out_path, &key()), "include edit must miss");
    fs::write(&defs, "localparam W = 8;\n").unwrap();
    assert!(build_cache::try_check_hit(&out_path, &key()), "restored include must hit");

    // Option changes invalidate.
    assert!(!build_cache::try_check_hit(&out_path, &make_key("other", vec![], HashMap::new())));
    assert!(!build_cache::try_check_hit(&out_path, &make_key("ct", vec!["FOO=1".into()], HashMap::new())));
    let mut prm = HashMap::new();
    prm.insert("W".to_string(), 4i64);
    assert!(!build_cache::try_check_hit(&out_path, &make_key("ct", vec![], prm)));

    // Corrupt or delete the output.
    let bytes = fs::read(&out_path).unwrap();
    let mut bad = bytes.clone();
    let mid = bad.len() / 2;
    bad[mid] ^= 0xFF;
    fs::write(&out_path, &bad).unwrap();
    assert!(!build_cache::try_check_hit(&out_path, &key()), "corrupt output must miss");
    fs::write(&out_path, &bytes).unwrap();
    assert!(build_cache::try_check_hit(&out_path, &key()), "restored output must hit");
    fs::remove_file(&out_path).unwrap();
    assert!(!build_cache::try_check_hit(&out_path, &key()), "deleted output must miss");
}

#[test]
fn uhdm_sva_throughout_intersect_within_first_match_and_accept_reject() {
    let src = r#"
module sva_ops_dut(
    input logic clk, rst, err, req, busy, ack, a, b, c, d
);
    ap_throughout: assert property (@(posedge clk) req |-> (busy throughout (##2 ack)));
    ap_intersect:  assert property (@(posedge clk) (a ##1 b) intersect (c ##1 d));
    ap_within:     assert property (@(posedge clk) (a ##1 b) within (c ##[1:3] d));
    ap_firstmatch: assert property (@(posedge clk) first_match(a ##[1:2] b) |-> c);
    ap_accept:     assert property (@(posedge clk) accept_on(rst) (req |=> ack));
    ap_reject:     assert property (@(posedge clk) reject_on(err) (req |=> ack));
    ap_saccept:    assert property (@(posedge clk) sync_accept_on(rst) (req |=> ack));
    ap_sreject:    assert property (@(posedge clk) sync_reject_on(err) (req |=> ack));
endmodule
"#;
    let tree = SyntaxTree::from_text(src);
    assert!(tree.diagnostics().is_empty(), "diags: {:?}", tree.diagnostics());
    let mut opts = ElaborationOptions::new();
    opts.top_module = "sva_ops_dut".to_string();
    let db = UhdmElaborator::elaborate(&[&tree], &opts);
    assert!(db.elaboration_errors().is_empty(), "errs: {:?}", db.elaboration_errors());

    let expected_ops = [
        ("throughout", VPI_THROUGHOUT_OP),
        ("within", VPI_WITHIN_OP),
        ("intersect", VPI_INTERSECT_OP),
        ("first_match", VPI_FIRST_MATCH_OP),
        ("accept_on", VPI_ACCEPT_ON_OP),
        ("reject_on", VPI_REJECT_ON_OP),
        ("sync_accept_on", VPI_SYNC_ACCEPT_ON_OP),
        ("sync_reject_on", VPI_SYNC_REJECT_ON_OP),
    ];

    for (label, code) in expected_ops {
        let found = db.all_nodes().iter().any(|n| {
            n.object_type() == UhdmObjectType::Operation
                && n.get_int_field("VpiOpType") == Some(code as i64)
        });
        assert!(found, "missing expected SVA op '{label}' (VpiOpType={code})");
    }

    // Verify Cap'n Proto packed UHDM roundtrip preserves all 8 SVA ops.
    let bytes = db.to_packed_bytes();
    let rt = UhdmDatabase::from_packed_bytes(&bytes).expect("capnp roundtrip");
    for (label, code) in expected_ops {
        let found = rt.all_nodes().iter().any(|n| {
            n.object_type() == UhdmObjectType::Operation
                && n.get_int_field("VpiOpType") == Some(code as i64)
        });
        assert!(found, "lost SVA op '{label}' (VpiOpType={code}) after Cap'n Proto roundtrip");
    }
}

#[test]
fn concurrent_action_schema() {
    let valid = parse_ok("module t(input bit clk); int n; assume property (@(posedge clk) clk); assert property (@(posedge clk) clk) else n++; endmodule");
    let db = UhdmElaborator::elaborate(&[&valid], &ElaborationOptions::new());
    assert!(db.elaboration_errors().is_empty());
    let restored = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).unwrap();
    assert!(restored.all_nodes().iter().any(|n|
        n.object_type() == UhdmObjectType::AssertStmt && n.get_ref_field("Else_stmt").is_some()));
    let bad = parse_ok("module t(input bit clk); int n;\nassume property (@(posedge clk) clk) else n++; endmodule");
    let rejected = UhdmElaborator::elaborate(&[&bad], &ElaborationOptions::new());
    let errors = rejected.elaboration_errors();
    assert_eq!(errors.len(), 1);
    assert!(errors[0].starts_with("VFE_UNSUPPORTED_SVA_ELSE ") && errors[0].contains(":2 "));
}

#[test]
fn indexed_update_identity() {
    let tree = parse_ok("module t; int a[4]; int i; initial begin a[i]++; --a[i]; a[i] += 3; a[i] = a[i] + 1; end endmodule");
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let restored = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).unwrap();
    let mut counts = [0, 0];
    for a in restored.all_nodes().iter().filter(|n| n.object_type() == UhdmObjectType::Assignment) {
        let lhs = a.get_ref_field("Lhs").unwrap();
        let rhs = restored.node(a.get_ref_field("Rhs").unwrap());
        let args = rhs.get_list_field("Operands");
        assert_eq!(args.len(), 2);
        counts[usize::from(lhs == args[0])] += 1;
    }
    assert_eq!(counts, [1, 3]);
}

// A fork must survive packing as a parallel block with its own barrier.
#[test]
fn fork_join_modes() {
    let tree = parse_ok("module t; int x; initial fork x=1; join initial fork x=2; join_none initial fork : f x=3; join_any initial begin wait fork; disable fork; end endmodule");
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let restored = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).unwrap();
    // Packed zero fields may be absent. Check the source policy explicitly.
    let original: Vec<_> = db.all_nodes().iter()
        .filter(|n| n.object_type() == UhdmObjectType::ForkStmt)
        .map(|n| n.get_int_field("VpiJoinType")).collect();
    assert_eq!(original, [Some(0), Some(1)]);
    let modes = |kind| restored.all_nodes().iter().filter(|n| n.object_type() == kind)
        .map(|n| n.get_int_field("VpiJoinType").unwrap_or(0)).collect::<Vec<_>>();
    assert_eq!(modes(UhdmObjectType::ForkStmt), [0, 1]);
    assert_eq!(modes(UhdmObjectType::NamedFork), [2]);
    for kind in [UhdmObjectType::WaitFork, UhdmObjectType::DisableFork] {
        assert_eq!(restored.all_nodes().iter().filter(|n| n.object_type() == kind).count(), 1);
    }
}

// Both a controlled assignment and an empty wait must survive packing.
#[test]
fn conditional_wait() {
    let tree = parse_ok("module t; bit a,b; initial begin wait(a) b=1; wait(b); end endmodule");
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let restored = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).unwrap();
    let waits: Vec<_> = restored.all_nodes().iter()
        .filter(|n| n.object_type() == UhdmObjectType::WaitStmt).collect();
    assert_eq!(waits.len(), 2);
    assert!(waits.iter().all(|w| w.get_ref_field("VpiCondition").is_some()));
    let body = restored.node(waits[0].get_ref_field("VpiStmt").unwrap());
    assert_eq!(body.object_type(), UhdmObjectType::Assignment);
}

// Preserve group order and translate packed indices across a packed reload.
#[test]
fn partial_stream() {
    let tree = parse_ok("module t; bit [3:0] x; bit [0:3] a; bit [7:4] b; bit [3:0] y; initial begin y={<<3{x}}; y={<<3{a}}; y={<<3{b}}; end endmodule");
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let restored = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).unwrap();
    let parts: Vec<_> = restored.all_nodes().iter()
        .filter(|n| n.object_type() == UhdmObjectType::PartSelect).collect();
    assert_eq!(parts.len(), 6);
    for (i, bound) in [2,0,3,3,1,3,0,0,6,4,7,7].iter().enumerate() {
        let key = if i % 2 == 0 { "Left_range" } else { "Right_range" };
        let c = restored.node(parts[i / 2].get_ref_field(key).unwrap());
        assert_eq!(c.get_string_field("VpiValue").unwrap(), format!("UINT:{bound}"));
    }
}

// Reject invalid or unsupported reversals with their original location.
#[test]
fn partial_stream_errors() {
    let tree = parse_ok("module t; bit [64:0] x,y; initial begin y={<<0{x}}; y={<<1{x}}; y={<<3{x+x}}; end endmodule");
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    assert_eq!(db.elaboration_errors().len(), 3);
    assert!(db.elaboration_errors().iter().all(|e| e.starts_with("VFE_STREAM_SLICE ") && e.contains(":1 ")));
}

// Qualification within P must not recursively elaborate the same package.
#[test]
fn package_self_type() {
    let tree = parse_ok("package P; typedef logic [11:0] word_t; typedef P::word_t alias_t; endpackage module t; P::alias_t a; endmodule");
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    let restored = UhdmDatabase::from_packed_bytes(&db.to_packed_bytes()).unwrap();
    let var = restored.all_nodes().iter().find(|n| n.object_type() == UhdmObjectType::LogicVar
        && n.get_string_field("VpiName") == Some("a")).unwrap();
    assert_eq!(var.get_int_field("VpiSize"), Some(12));
}

// Missing package members must fail without recursive elaboration.
#[test]
fn package_self_type_missing() {
    let tree = parse_ok("package P; typedef P::missing bad_t; endpackage module t; import P::*; bad_t v; endmodule");
    let db = UhdmElaborator::elaborate(&[&tree], &ElaborationOptions::new());
    assert!(db.elaboration_errors().iter().any(|e| e.starts_with("VFE_PACKAGE_TYPE ")));
}
