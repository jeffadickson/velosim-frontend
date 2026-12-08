using System.Text;
using Hedgehog.Linq;
using CGen = CsCheck.Gen;
using HGen = Hedgehog.Linq.Gen;
using HRange = Hedgehog.Linq.Range;

namespace Vfe.FuzzTests;

/// <summary>
/// Parameterized SystemVerilog generator producing parseable & elaboratable multi-feature designs
/// (packages, structs/unions, interfaces/modports, hierarchies, generates, streaming, case/inside, always_ff/comb)
/// as well as deterministic mutations for robustness fuzzing.
/// </summary>
internal readonly record struct SvDesignSpec(
    int Width,
    bool SignedLeaf,
    int OpKind,
    int ResetKind,
    int StreamKind,
    int CaseKind,
    bool UseIfaceArray,
    bool UseMacro,
    bool DescLoop,
    uint ConstSeed)
{
    public string RenderSv()
    {
        int w = Width is 4 or 8 or 12 or 16 ? Width : 8;
        int hw = w / 2;
        uint c1 = (ConstSeed % 15u) + 1u;
        uint c2 = ((ConstSeed >> 4) % 7u) + 1u;

        var sb = new StringBuilder(4096);
        if (UseMacro)
        {
            sb.Append("`define FZ_XOR(A, B) ((A) ^ (B))\n");
            sb.Append("`ifdef FZ_UNDEF\n");
            sb.Append("`define FZ_DEAD 1\n");
            sb.Append("`else\n");
            sb.Append("`define FZ_BIAS ").Append(w).Append("'d").Append(c1).Append('\n');
            sb.Append("`endif\n");
        }

        sb.Append($"package fz_pkg;\n");
        sb.Append($"  typedef struct packed {{ logic [{hw - 1}:0] hi; logic [{hw - 1}:0] lo; }} pair_s;\n");
        sb.Append($"  typedef union packed {{ logic [{w - 1}:0] raw; pair_s s; }} word_u;\n");
        sb.Append($"  typedef enum logic [1:0] {{ M0 = 2'd0, M1 = 2'd1, M2 = 2'd2, M3 = 2'd3 }} mode_e;\n");
        sb.Append($"  localparam int LP_OFF = {c2};\n");
        sb.Append($"  function automatic logic [{w - 1}:0] pkg_mix(input logic [{w - 1}:0] x);\n");
        sb.Append($"    return x ^ {w}'d{c1};\n");
        sb.Append($"  endfunction\n");
        sb.Append($"endpackage\n\n");

        sb.Append($"interface fz_if #(parameter int DW = {hw}) ();\n");
        sb.Append($"  logic [DW-1:0] fwd;\n");
        sb.Append($"  logic [DW-1:0] rev;\n");
        sb.Append($"  logic en;\n");
        sb.Append($"  modport drv (output fwd, output en, input rev);\n");
        sb.Append($"  modport rcv (input fwd, input en, output rev);\n");
        sb.Append($"endinterface\n\n");

        sb.Append($"module fz_if_sub #(parameter int DW = {hw}) (fz_if.rcv bus);\n");
        sb.Append($"  assign bus.rev = bus.en ? (bus.fwd ^ {hw}'d{c2}) : ~bus.fwd;\n");
        sb.Append($"endmodule\n\n");

        if (UseIfaceArray)
        {
            sb.Append($"module fz_if_arr_sub #(parameter int DW = {hw}) (fz_if bus [1:0]);\n");
            sb.Append($"  assign bus[0].rev = bus[0].en ? bus[0].fwd : {hw}'d0;\n");
            sb.Append($"  assign bus[1].rev = bus[1].en ? ~bus[1].fwd : bus[1].fwd;\n");
            sb.Append($"endmodule\n\n");
        }

        string signKw = SignedLeaf ? "signed" : "";
        sb.Append($"module fz_leaf #(parameter int LW = {hw}, parameter type T = logic [LW-1:0]) (\n");
        sb.Append($"  input  logic {signKw} [LW+1:2] x,\n");
        sb.Append($"  input  logic {signKw} [LW-1:0] y,\n");
        sb.Append($"  output T z\n");
        sb.Append($");\n");
        string expr = OpKind switch
        {
            0 => "x + y",
            1 => "x - y",
            2 => $"x ^ (y << {c2 % (uint)Math.Max(1, hw)})",
            3 => SignedLeaf ? "$signed(x) >>> 1" : "x >> 1",
            _ => "(|x) ? (x | y) : (~y)",
        };
        sb.Append($"  assign z = T'({expr});\n");
        sb.Append($"endmodule\n\n");

        sb.Append($"module fuzz_top import fz_pkg::*; #(parameter int W = {w}) (\n");
        sb.Append($"  input  logic clk,\n");
        sb.Append($"  input  logic rst,\n");
        sb.Append($"  input  logic rst_n,\n");
        sb.Append($"  input  logic [W-1:0] a,\n");
        sb.Append($"  input  logic [W-1:0] b,\n");
        sb.Append($"  input  logic [1:0] op,\n");
        sb.Append($"  input  logic sel,\n");
        sb.Append($"  output logic [W-1:0] y_comb,\n");
        sb.Append($"  output logic [W-1:0] y_ff,\n");
        sb.Append($"  output logic [W/2-1:0] y_if,\n");
        sb.Append($"  output logic [W/2-1:0] y_stream\n");
        sb.Append($");\n");
        sb.Append($"  localparam int CLW = $clog2(W) + 1;\n");
        sb.Append($"  pair_s ps;\n");
        sb.Append($"  word_u wu;\n");
        sb.Append($"  logic [1:0][W/2-1:0] p2d;\n");
        sb.Append($"  logic [W/2-1:0] mem [0:3];\n");
        sb.Append($"  assign ps = '{{hi: a[W-1:W/2], lo: b[W/2-1:0]}};\n");
        sb.Append($"  assign wu.raw = pkg_mix(a ^ b);\n");

        string leafOut = "  logic [W/2-1:0] g_lane [0:1];\n" +
                         "  for (genvar gi = 0; gi < 2; gi++) begin : g_row\n" +
                         $"    fz_leaf #(.LW(W/2), .T(logic [W/2-1:0])) u_leaf (.x(a[W/2+gi : gi+1]), .y(b[W/2-1:0]), .z(g_lane[gi]));\n" +
                         "  end\n";
        sb.Append(leafOut);

        sb.Append(StreamKind switch
        {
            0 => "  assign y_stream = {<<{ps.hi}};\n",
            1 => "  assign y_stream = {<<2{ps.lo}};\n",
            _ => "  assign y_stream = {>>2{wu.s.hi}};\n",
        });

        if (UseIfaceArray)
        {
            sb.Append("  fz_if #(W/2) u_arr [1:0] ();\n");
            sb.Append("  assign u_arr[0].fwd = g_lane[0];\n");
            sb.Append("  assign u_arr[0].en = sel;\n");
            sb.Append("  assign u_arr[1].fwd = g_lane[1];\n");
            sb.Append("  assign u_arr[1].en = ~sel;\n");
            sb.Append("  fz_if_arr_sub #(W/2) u_arr_sub (.bus(u_arr));\n");
            sb.Append("  assign y_if = u_arr[0].rev ^ u_arr[1].rev;\n");
        }
        else
        {
            sb.Append("  fz_if #(W/2) u_if ();\n");
            sb.Append("  assign u_if.fwd = g_lane[0];\n");
            sb.Append("  assign u_if.en = sel;\n");
            sb.Append("  fz_if_sub #(W/2) u_if_sub (.bus(u_if.rcv));\n");
            sb.Append("  assign y_if = u_if.rev;\n");
        }

        sb.Append("  always_comb begin\n");
        sb.Append("    p2d = '0;\n");
        if (CaseKind == 0)
        {
            sb.Append("    case (mode_e'(op))\n");
            sb.Append("      M0: p2d[0] = ps.lo ^ y_stream;\n");
            sb.Append("      M1: p2d[1] = ps.hi & g_lane[1];\n");
            sb.Append("      default: begin\n");
        }
        else if (CaseKind == 1)
        {
            sb.Append("    casez (op)\n");
            sb.Append("      2'b0?: p2d[0] = ps.lo ^ y_stream;\n");
            sb.Append("      default: begin\n");
        }
        else
        {
            sb.Append("    case (op) inside\n");
            sb.Append("      [2'd0:2'd1]: p2d[0] = ps.lo ^ y_stream;\n");
            sb.Append("      default: begin\n");
        }

        if (DescLoop)
            sb.Append($"        for (int i = 1; i >= 0; i--) p2d[i] = {hw}'(ps.lo + {hw}'(i));\n");
        else
            sb.Append($"        for (int i = 0; i < 2; i++) p2d[i] = {hw}'(ps.hi ^ {hw}'(i));\n");

        sb.Append("      end\n");
        sb.Append("    endcase\n");
        sb.Append($"    y_comb = {{p2d[1], p2d[0]}} ^ wu.raw[W-1:0];\n");
        if (UseMacro)
            sb.Append("    y_comb = `FZ_XOR(y_comb, `FZ_BIAS);\n");
        sb.Append("  end\n\n");

        sb.Append(ResetKind switch
        {
            0 => "  always_ff @(posedge clk) begin\n    if (rst) y_ff <= '0;\n    else y_ff <= y_comb ^ {g_lane[1], g_lane[0]};\n  end\n",
            1 => "  always_ff @(posedge clk or posedge rst) begin\n    if (rst) y_ff <= '0;\n    else y_ff <= y_comb + CLW'(1);\n  end\n",
            _ => "  always_ff @(posedge clk or negedge rst_n) begin\n    if (!rst_n) y_ff <= '0;\n    else y_ff <= y_comb - {g_lane[0], g_lane[1]};\n  end\n",
        });

        sb.Append("  always_ff @(posedge clk) begin\n");
        sb.Append("    if (rst) begin\n");
        sb.Append("      for (int m = 0; m < 4; m++) mem[m] <= '0;\n");
        sb.Append("    end else begin\n");
        sb.Append("      mem[op] <= p2d[sel];\n");
        sb.Append("    end\n");
        sb.Append("  end\n");
        sb.Append("endmodule\n");
        return sb.ToString();
    }
}

internal static class SvGrammarGen
{
    public static CsCheck.Gen<SvDesignSpec> CsSpecGen { get; } =
        CGen.Select(
            CGen.Select(CGen.Int[0, 3], static i => (i + 1) * 4),
            CGen.Bool,
            CGen.Int[0, 4],
            CGen.Int[0, 2],
            CGen.Int[0, 2],
            CGen.Int[0, 2],
            CGen.Bool,
            CGen.Bool,
            CGen.Bool,
            CGen.UInt[0, 1023],
            static (w, sgn, op, rst, st, cs, ia, mac, dl, seed) =>
                new SvDesignSpec(w, sgn, op, rst, st, cs, ia, mac, dl, seed));

    public static CsCheck.Gen<string> CsValidSvGen { get; } =
        CGen.Select(CsSpecGen, static s => s.RenderSv());

    private static readonly string[] s_corruptTokens =
        [";", "begin", "end", "endmodule", "`ifdef X", "4'b10xz", "[", "((", "interface ", "genvar "];

    public static CsCheck.Gen<string> CsCorruptSvGen { get; } =
        CGen.Select(
            CsValidSvGen,
            CGen.Int[0, 4],
            CGen.Int[0, 120],
            CGen.Select(CGen.Int[0, s_corruptTokens.Length - 1], static i => s_corruptTokens[i]),
            static (src, mode, pos, tok) =>
            {
                if (src.Length == 0) return tok;
                int idx = Math.Clamp(pos % src.Length, 0, src.Length);
                return mode switch
                {
                    0 => src[..idx],
                    1 => src[..idx] + tok + src[idx..],
                    2 => src[..idx] + src[Math.Min(src.Length, idx + 17)..],
                    3 => tok + "\n" + src,
                    _ => src.Replace("endmodule", "end"),
                };
            });

    public static Hedgehog.Gen<SvDesignSpec> HhSpecGen { get; } =
        from w in HGen.Item(new[] { 4, 8, 12, 16 })
        from sgn in HGen.Bool
        from op in HGen.Int32(HRange.Constant(0, 4))
        from rst in HGen.Int32(HRange.Constant(0, 2))
        from st in HGen.Int32(HRange.Constant(0, 2))
        from cs in HGen.Int32(HRange.Constant(0, 2))
        from ia in HGen.Bool
        from mac in HGen.Bool
        from dl in HGen.Bool
        from seed in HGen.UInt32(HRange.Constant(0u, 1023u))
        select new SvDesignSpec(w, sgn, op, rst, st, cs, ia, mac, dl, seed);

    public static Hedgehog.Gen<string> HhValidSvGen { get; } =
        from spec in HhSpecGen
        select spec.RenderSv();
}
