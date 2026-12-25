using CsCheck;

namespace Vfe.FuzzTests;

internal static class SvPieces
{
    // Directives, uses of macros and quotes in any order, most of them incomplete or misplaced.
    private static readonly string[] s_pieces =
    [
        " ", "\n", "\t", "\r\n", " \\\n", "\\", "// note\n", "/* note */", "/*", "`define A 1\n", "`define B(x) x+x\n",
        "`define C(x, y=2) `\"x``y`\"\n", "`define D `A \\\n `B(3)\n", "`define E(x) `ifdef A x `endif\n", "`define ", "`undef A\n", "`undefineall\n",
        "`A", "`B(", "`B(4)", "`C(p,q)", "`C(p)", "`C", "`D", "`E(5)", "`B(`A)", "`B(`B( `A ))", "`C(`A, `B(1))", "`B(`__LINE__)", "`B(`NONE)", "`A()", "`NONE", "`NONE(1)", "`", "``", "`\"", "`\"\"\"", "`\\`\"",
        "`ifdef A\n", "`ifndef A\n", "`elsif B\n", "`else\n", "`endif\n", "`ifdef (A && !B)\n", "`include \"none.svh\"\n", "`include <none>\n", "`include `A\n",
        "`timescale 1ns/1ps\n", "`timescale 1", "`default_nettype none\n", "`celldefine\n", "`endcelldefine\n", "`resetall\n", "`line 3 \"f.sv\" 1\n",
        "`begin_keywords \"1364-2001\"\n", "`end_keywords\n", "`pragma protect begin\n", "`pragma x=(1,y)\n", "`uselib dir=x\n",
        "`unconnected_drive pull0\n", "`nounconnected_drive\n", "`__FILE__", "`__LINE__",
        "(", ")", "[", "]", "{", "}", ",", ";", "=", "+", ".", "::", "'", "'{", "#", "@", "\"", "\"text\"", "\"\"\"", "\"\"\"text\"\"\"", "\\esc ", "$", "$x",
        "module t;", "endmodule", "begin", "end", "initial", "assign x = ", "class", "function", "wire w;", "a", "4'b1x", "8'h", "1.5", "1.", "1e", "3ns", "'1", "case", "if",
        "\0", "\u00e9", "\ud83d\ude00",
    ];

    public static Gen<string> CsPieces { get; } =
        Gen.Select(Gen.Int[0, s_pieces.Length - 1].Array[0, 30], static picks => string.Concat(picks.Select(i => s_pieces[i])));
}
