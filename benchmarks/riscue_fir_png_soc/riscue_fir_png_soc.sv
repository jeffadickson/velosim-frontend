// Stress-test SoC: RISCue RV32IMC control core + 4-lane RGBA FIR bank + hardware PNG encoder, replicated NUM_TILES times.
// Pixel path: AXI-Stream RGBA bytes -> per-channel dsp_fir -> clamp -> png_axi -> AXI-Stream PNG bytes.
// Control path: riscue_axi_core (AXI4-Lite master) -> {riscue_axi_ecc_ram @0x0, CSR bank @0x1000_0000}.
module riscue_fir_png_tile #(
    parameter integer MAX_WIDTH = 16,
    parameter integer MAX_HEIGHT = 16,
    parameter bit INDEX_MATCHES = 1'b1
)(
    input  logic clk, rst_n, cpu_halt,
    input  logic cfg_valid,
    output logic cfg_ready,
    input  logic [15:0] width, height,
    input  logic [7:0] s_axis_tdata,
    input  logic s_axis_tvalid,
    output logic s_axis_tready,
    input  logic s_axis_tlast,
    output logic [7:0] m_axis_tdata,
    output logic m_axis_tvalid,
    input  logic m_axis_tready,
    output logic m_axis_tlast,
    output logic frame_error,
    output logic [31:0] png_byte_count,
    output logic png_done,
    output logic [31:0] pc,
    output logic retire_valid,
    output logic fatal
);
    // ---------------- RISC-V core + ECC RAM + AXI4-Lite routing ----------------
    logic [31:0] m_awaddr, m_wdata, m_araddr, m_rdata;
    logic [2:0] m_awprot, m_arprot;
    logic [3:0] m_wstrb;
    logic m_awvalid, m_awready, m_wvalid, m_wready, m_bvalid, m_bready, m_arvalid, m_arready, m_rvalid, m_rready;
    logic [1:0] m_bresp, m_rresp;

    riscue_axi_core #(
        .BUS_TIMEOUT(1024), .RF_TMR(1'b0), .FI_ENABLE(1'b0), .EARLY_JUMP(1'b1),
        .MEMORY_FAULT_INPUT(1'b0), .MONITOR_CONTROL(1'b0)
    ) core (
        .aclk(clk), .aresetn(rst_n),
        .external_irq(1'b0), .external_memory_fault(1'b0),
        .halt_request(cpu_halt), .boot_pc(32'h0),
        .quiescent(), .bridge_idle(),
        .m_axi_awaddr(m_awaddr), .m_axi_awprot(m_awprot), .m_axi_awvalid(m_awvalid), .m_axi_awready(m_awready),
        .m_axi_wdata(m_wdata), .m_axi_wstrb(m_wstrb), .m_axi_wvalid(m_wvalid), .m_axi_wready(m_wready),
        .m_axi_bresp(m_bresp), .m_axi_bvalid(m_bvalid), .m_axi_bready(m_bready),
        .m_axi_araddr(m_araddr), .m_axi_arprot(m_arprot), .m_axi_arvalid(m_arvalid), .m_axi_arready(m_arready),
        .m_axi_rdata(m_rdata), .m_axi_rresp(m_rresp), .m_axi_rvalid(m_rvalid), .m_axi_rready(m_rready),
        .halted(), .fatal(fatal), .trap(), .pc(pc), .trap_cause(), .trap_value(),
        .retire_valid(retire_valid), .retire_pc(), .retire_insn(), .retire_result(), .retire_rd(),
        .corrected_event(), .disagreement_event(), .bridge_fatal(),
        .core_event_flags(), .core_event_address(),
        .fi_valid(1'b0), .fi_target(4'd0), .fi_index(32'd0), .fi_mask(512'd0), .fi_ack()
    );

    wire aw_csr = m_awaddr[31:28] == 4'h1;
    wire ar_csr = m_araddr[31:28] == 4'h1;
    logic wr_sel_r, rd_sel_r;
    wire w_to_csr = m_awvalid ? aw_csr : wr_sel_r;

    logic ram_awready, ram_wready, ram_bvalid, ram_arready, ram_rvalid;
    logic [1:0] ram_bresp, ram_rresp;
    logic [31:0] ram_rdata;
    logic csr_bvalid, csr_rvalid;
    logic [31:0] csr_rdata_r;
    logic [31:0] csr_dim;
    logic [1:0] csr_fault;
    logic csr_kick;

    wire csr_awready = m_wvalid && w_to_csr && !csr_bvalid;
    wire csr_wready = m_awvalid && aw_csr && !csr_bvalid;
    wire csr_arready = !csr_rvalid;

    assign m_awready = aw_csr ? csr_awready : ram_awready;
    assign m_wready = w_to_csr ? csr_wready : ram_wready;
    assign m_arready = ar_csr ? csr_arready : ram_arready;
    assign m_bvalid = wr_sel_r ? csr_bvalid : ram_bvalid;
    assign m_bresp = wr_sel_r ? 2'b00 : ram_bresp;
    assign m_rvalid = rd_sel_r ? csr_rvalid : ram_rvalid;
    assign m_rresp = rd_sel_r ? 2'b00 : ram_rresp;
    assign m_rdata = rd_sel_r ? csr_rdata_r : ram_rdata;

    riscue_axi_ecc_ram #(.WORDS(1024), .BASE_ADDRESS(32'h0000_0000), .FI_ENABLE(1'b0)) ram (
        .aclk(clk), .aresetn(rst_n), .memory_reset(1'b0), .scrub_enable(1'b1), .idle(),
        .s_axi_awaddr(m_awaddr), .s_axi_awprot(m_awprot), .s_axi_awvalid(m_awvalid && !aw_csr), .s_axi_awready(ram_awready),
        .s_axi_wdata(m_wdata), .s_axi_wstrb(m_wstrb), .s_axi_wvalid(m_wvalid && !w_to_csr), .s_axi_wready(ram_wready),
        .s_axi_bresp(ram_bresp), .s_axi_bvalid(ram_bvalid), .s_axi_bready(m_bready && !wr_sel_r),
        .s_axi_araddr(m_araddr), .s_axi_arprot(m_arprot), .s_axi_arvalid(m_arvalid && !ar_csr), .s_axi_arready(ram_arready),
        .s_axi_rdata(ram_rdata), .s_axi_rresp(ram_rresp), .s_axi_rvalid(ram_rvalid), .s_axi_rready(m_rready && !rd_sel_r),
        .fi_valid(1'b0), .fi_target(4'd0), .fi_index(32'd0), .fi_mask(512'd0), .fi_ack(),
        .fatal(), .corrected_event(), .disagreement_event(), .event_valid(),
        .corrected_count(), .uncorrectable_count(), .disagreement_count(), .fatal_count(),
        .last_error_address(), .last_error_syndrome()
    );

    // ---------------- CSR bank ----------------
    wire csr_wr_fire = m_awvalid && aw_csr && m_wvalid && w_to_csr && !csr_bvalid;
    wire csr_rd_fire = m_arvalid && ar_csr && !csr_rvalid;
    logic png_cfg_ready, png_frame_error;
    always_ff @(posedge clk) begin
        if (!rst_n) begin
            wr_sel_r <= 1'b0; rd_sel_r <= 1'b0;
            csr_bvalid <= 1'b0; csr_rvalid <= 1'b0; csr_rdata_r <= 32'd0;
            csr_dim <= {16'd8, 16'd8}; csr_fault <= 2'd0; csr_kick <= 1'b0;
        end else begin
            csr_kick <= 1'b0;
            if (m_awvalid && m_awready) wr_sel_r <= aw_csr;
            if (m_arvalid && m_arready) rd_sel_r <= ar_csr;
            if (csr_bvalid && m_bready && wr_sel_r) csr_bvalid <= 1'b0;
            if (csr_rvalid && m_rready && rd_sel_r) csr_rvalid <= 1'b0;
            if (csr_wr_fire) begin
                csr_bvalid <= 1'b1;
                case (m_awaddr[3:2])
                    2'd0: csr_dim <= m_wdata;
                    2'd1: begin csr_fault <= m_wdata[1:0]; csr_kick <= m_wdata[8]; end
                    default: ;
                endcase
            end
            if (csr_rd_fire) begin
                csr_rvalid <= 1'b1;
                case (m_araddr[3:2])
                    2'd0: csr_rdata_r <= csr_dim;
                    2'd1: csr_rdata_r <= {30'd0, csr_fault};
                    2'd2: csr_rdata_r <= {png_frame_error, png_cfg_ready, png_done, 29'd0};
                    default: csr_rdata_r <= png_byte_count;
                endcase
            end
        end
    end

    // ---------------- 4-lane RGBA FIR bank ----------------
    logic [1:0] in_ch, out_ch;
    logic [3:0] lane_in_ready, lane_out_valid;
    logic signed [31:0] lane_result [0:3];
    logic png_s_tready;
    logic lane3_last;

    assign s_axis_tready = lane_in_ready[in_ch];
    wire in_fire = s_axis_tvalid && s_axis_tready;

    genvar c;
    generate
        for (c = 0; c < 4; c = c + 1) begin : g_lane
            dsp_fir fir (
                .clk(clk), .reset(!rst_n),
                .in_valid(s_axis_tvalid && in_ch == c),
                .out_ready(png_s_tready && out_ch == c),
                .sample({8'sd0, s_axis_tdata}),
                .fault(csr_fault),
                .in_ready(lane_in_ready[c]),
                .out_valid(lane_out_valid[c]),
                .result(lane_result[c])
            );
        end
    endgenerate

    wire signed [31:0] scaled = lane_result[out_ch] >>> 4;
    wire [7:0] clamped = scaled <= 0 ? 8'd0 : (scaled >= 255 ? 8'd255 : scaled[7:0]);
    wire [7:0] png_s_tdata = clamped;
    wire png_s_tvalid = lane_out_valid[out_ch];
    wire png_s_tlast = out_ch == 2'd3 && lane3_last;

    always_ff @(posedge clk) begin
        if (!rst_n) begin
            in_ch <= 2'd0; out_ch <= 2'd0; lane3_last <= 1'b0;
        end else begin
            if (in_fire) begin
                in_ch <= s_axis_tlast ? 2'd0 : in_ch + 2'd1;
                if (in_ch == 2'd3) lane3_last <= s_axis_tlast;
            end
            if (png_s_tvalid && png_s_tready) out_ch <= png_s_tlast ? 2'd0 : out_ch + 2'd1;
        end
    end

    // ---------------- PNG encoder ----------------
    wire cfg_ext = cfg_valid;
    wire png_cfg_valid = cfg_valid || csr_kick;
    wire [15:0] png_w = cfg_ext ? width : csr_dim[15:0];
    wire [15:0] png_h = cfg_ext ? height : csr_dim[31:16];
    png_axi #(.MAX_WIDTH(MAX_WIDTH), .MAX_HEIGHT(MAX_HEIGHT), .INDEX_MATCHES(INDEX_MATCHES)) png (
        .clk(clk), .rst_n(rst_n),
        .cfg_valid(png_cfg_valid), .cfg_ready(png_cfg_ready), .width(png_w), .height(png_h),
        .s_axis_tdata(png_s_tdata), .s_axis_tvalid(png_s_tvalid), .s_axis_tready(png_s_tready), .s_axis_tlast(png_s_tlast),
        .m_axis_tdata(m_axis_tdata), .m_axis_tvalid(m_axis_tvalid), .m_axis_tready(m_axis_tready), .m_axis_tlast(m_axis_tlast),
        .frame_error(png_frame_error)
    );
    assign cfg_ready = png_cfg_ready;
    assign frame_error = png_frame_error;

    always_ff @(posedge clk) begin
        if (!rst_n) begin
            png_byte_count <= 32'd0; png_done <= 1'b0;
        end else begin
            if (png_cfg_valid && png_cfg_ready) begin png_byte_count <= 32'd0; png_done <= 1'b0; end
            else if (m_axis_tvalid && m_axis_tready) begin
                png_byte_count <= png_byte_count + 32'd1;
                if (m_axis_tlast) png_done <= 1'b1;
            end
        end
    end
endmodule

module riscue_fir_png_soc #(
    parameter integer NUM_TILES = 1,
    parameter integer MAX_WIDTH = 16,
    parameter integer MAX_HEIGHT = 16,
    parameter bit INDEX_MATCHES = 1'b1
)(
    input  logic clk, rst_n, cpu_halt,
    input  logic cfg_valid,
    output logic cfg_ready,
    input  logic [15:0] width, height,
    input  logic [7:0] s_axis_tdata,
    input  logic s_axis_tvalid,
    output logic s_axis_tready,
    input  logic s_axis_tlast,
    output logic [7:0] m_axis_tdata,
    output logic m_axis_tvalid,
    input  logic m_axis_tready,
    output logic m_axis_tlast,
    output logic frame_error,
    output logic [31:0] png_byte_count,
    output logic png_done,
    output logic [31:0] pc,
    output logic retire_valid,
    output logic fatal,
    output logic [31:0] aux_signature
);
    logic [31:0] sig [0:NUM_TILES-1];
    genvar t;
    generate
        for (t = 0; t < NUM_TILES; t = t + 1) begin : g_tile
            if (t == 0) begin : g_primary
                riscue_fir_png_tile #(.MAX_WIDTH(MAX_WIDTH), .MAX_HEIGHT(MAX_HEIGHT), .INDEX_MATCHES(INDEX_MATCHES)) tile (
                    .clk(clk), .rst_n(rst_n), .cpu_halt(cpu_halt),
                    .cfg_valid(cfg_valid), .cfg_ready(cfg_ready), .width(width), .height(height),
                    .s_axis_tdata(s_axis_tdata), .s_axis_tvalid(s_axis_tvalid), .s_axis_tready(s_axis_tready), .s_axis_tlast(s_axis_tlast),
                    .m_axis_tdata(m_axis_tdata), .m_axis_tvalid(m_axis_tvalid), .m_axis_tready(m_axis_tready), .m_axis_tlast(m_axis_tlast),
                    .frame_error(frame_error), .png_byte_count(png_byte_count), .png_done(png_done),
                    .pc(pc), .retire_valid(retire_valid), .fatal(fatal)
                );
                assign sig[t] = 32'd0;
            end else begin : g_replica
                logic cfg_ready_i, s_ready_i, tvalid_i, tlast_i, ferr_i, done_i, retire_i, fatal_i;
                logic [7:0] tdata_i;
                logic [31:0] count_i, pc_i;
                riscue_fir_png_tile #(.MAX_WIDTH(MAX_WIDTH), .MAX_HEIGHT(MAX_HEIGHT), .INDEX_MATCHES(INDEX_MATCHES)) tile (
                    .clk(clk), .rst_n(rst_n), .cpu_halt(cpu_halt),
                    .cfg_valid(cfg_valid), .cfg_ready(cfg_ready_i), .width(width), .height(height),
                    .s_axis_tdata(s_axis_tdata ^ t[7:0]), .s_axis_tvalid(s_axis_tvalid), .s_axis_tready(s_ready_i), .s_axis_tlast(s_axis_tlast),
                    .m_axis_tdata(tdata_i), .m_axis_tvalid(tvalid_i), .m_axis_tready(1'b1), .m_axis_tlast(tlast_i),
                    .frame_error(ferr_i), .png_byte_count(count_i), .png_done(done_i),
                    .pc(pc_i), .retire_valid(retire_i), .fatal(fatal_i)
                );
                assign sig[t] = {tdata_i, 7'd0, tvalid_i, tlast_i, ferr_i, done_i, retire_i, fatal_i, cfg_ready_i, s_ready_i, 6'd0} ^ count_i ^ pc_i;
            end
        end
    endgenerate
    always_comb begin
        aux_signature = 32'd0;
        for (int i = 0; i < NUM_TILES; i++) aux_signature = aux_signature ^ sig[i];
    end
endmodule
