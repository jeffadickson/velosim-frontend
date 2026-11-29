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
