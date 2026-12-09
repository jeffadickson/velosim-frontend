// Verilator end-to-end testbench for riscue_fir_png_soc: streams an 8x8 RGBA frame through the 4-lane FIR bank
// and the PNG encoder, with input gaps and output backpressure. Writes the PNG and the expected filtered RGBA bytes.
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <vector>

#include "Vriscue_fir_png_soc.h"
#include "verilated.h"

static Vriscue_fir_png_soc* dut;
static uint64_t cycles = 0;

static void tick() {
    dut->clk = 0;
    dut->eval();
    dut->clk = 1;
    dut->eval();
    ++cycles;
}

int main(int argc, char** argv) {
    Verilated::commandArgs(argc, argv);
    dut = new Vriscue_fir_png_soc;
    const char* png_path = argc > 1 && argv[1][0] != '+' ? argv[1] : "/tmp/soc_out.png";
    const char* exp_path = "/tmp/soc_expected.bin";
    const int W = 8, H = 8;

    // Input frame: gradient + checkerboard.
    std::vector<uint8_t> in;
    for (int y = 0; y < H; ++y)
        for (int x = 0; x < W; ++x) {
            in.push_back(static_cast<uint8_t>(x * 32));
            in.push_back(static_cast<uint8_t>(y * 32));
            in.push_back(static_cast<uint8_t>(((x ^ y) & 1) ? 200 : 40));
            in.push_back(255);
        }

    // Golden model of the per-channel 4-tap FIR (taps -3, 7, 11, -2), >>>4, clamp.
    std::vector<uint8_t> expected(in.size());
    for (int c = 0; c < 4; ++c) {
        int32_t d1 = 0, d2 = 0, d3 = 0;
        for (size_t i = c; i < in.size(); i += 4) {
            int32_t s = in[i];
            int32_t sum = -3 * s + 7 * d1 + 11 * d2 - 2 * d3;
            int32_t v = sum >> 4;
            expected[i] = static_cast<uint8_t>(v <= 0 ? 0 : (v >= 255 ? 255 : v));
            d3 = d2; d2 = d1; d1 = s;
        }
    }
    if (FILE* f = fopen(exp_path, "wb")) { fwrite(expected.data(), 1, expected.size(), f); fclose(f); }

    dut->cpu_halt = 1;
    dut->cfg_valid = 0;
    dut->width = 0;
    dut->height = 0;
    dut->s_axis_tvalid = 0;
    dut->s_axis_tdata = 0;
    dut->s_axis_tlast = 0;
    dut->m_axis_tready = 0;
    dut->rst_n = 0;
    for (int i = 0; i < 16; ++i) tick();
    dut->rst_n = 1;
    for (int i = 0; i < 4; ++i) tick();

    // Configuration handshake.
    dut->cfg_valid = 1;
    dut->width = W;
    dut->height = H;
    bool accepted = false;
    for (int i = 0; i < 1000 && !accepted; ++i) {
        bool ready_before = dut->cfg_ready;
        tick();
        if (ready_before) accepted = true;
    }
    dut->cfg_valid = 0;
    if (!accepted) { fprintf(stderr, "FAIL: configuration never accepted\n"); return 1; }

    std::vector<uint8_t> out;
    size_t sent = 0;
    bool done = false;
    uint64_t limit = 20000000;
    uint32_t lfsr = 0xACE1u;
    while (!done && cycles < limit) {
        lfsr = (lfsr >> 1) ^ (-(lfsr & 1u) & 0xB400u);
        // Input side: occasional gaps.
        bool offer = sent < in.size() && (lfsr & 7) != 0;
        dut->s_axis_tvalid = offer;
        if (sent < in.size()) {
            dut->s_axis_tdata = in[sent];
            dut->s_axis_tlast = (sent + 1 == in.size());
        } else {
            dut->s_axis_tlast = 0;
        }
        // Output side: random backpressure.
        dut->m_axis_tready = ((lfsr >> 3) & 3) != 0;
        dut->eval();
        bool in_fire = offer && dut->s_axis_tready;
        bool out_fire = dut->m_axis_tvalid && dut->m_axis_tready;
        uint8_t out_byte = dut->m_axis_tdata;
        bool out_last = dut->m_axis_tlast;
        tick();
        if (in_fire) ++sent;
        if (out_fire) {
            out.push_back(out_byte);
            if (out_last) done = true;
        }
    }
    dut->s_axis_tvalid = 0;
    for (int i = 0; i < 8; ++i) tick();

    bool ok = true;
    if (!done) { fprintf(stderr, "FAIL: no TLAST within %llu cycles (sent=%zu out=%zu)\n", (unsigned long long)limit, sent, out.size()); ok = false; }
    if (sent != in.size()) { fprintf(stderr, "FAIL: only %zu of %zu input bytes accepted\n", sent, in.size()); ok = false; }
    if (dut->frame_error) { fprintf(stderr, "FAIL: frame_error set\n"); ok = false; }
    if (dut->fatal) { fprintf(stderr, "FAIL: RISCue fatal set\n"); ok = false; }
    static const uint8_t magic[8] = {0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A};
    if (out.size() <= 33) { fprintf(stderr, "FAIL: PNG too short (%zu bytes)\n", out.size()); ok = false; }
    else for (int i = 0; i < 8; ++i) if (out[i] != magic[i]) { fprintf(stderr, "FAIL: bad PNG signature\n"); ok = false; break; }
    if (dut->png_byte_count != out.size()) { fprintf(stderr, "FAIL: png_byte_count %u != %zu\n", dut->png_byte_count, out.size()); ok = false; }
    if (!dut->png_done) { fprintf(stderr, "FAIL: png_done not set\n"); ok = false; }

    if (FILE* f = fopen(png_path, "wb")) { fwrite(out.data(), 1, out.size(), f); fclose(f); }
    printf("%s: PNG bytes=%zu cycles=%llu pc=0x%08x aux_signature=0x%08x\n", ok ? "PASS" : "FAIL", out.size(),
           (unsigned long long)cycles, dut->pc, dut->aux_signature);
    delete dut;
    return ok ? 0 : 1;
}
