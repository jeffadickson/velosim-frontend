// A nonzero ascending origin and a singleton axis remain part of the type.
module top(input logic signed [2:4][1:1][5:2] lanes, output logic [11:0] word);
    assign word = lanes;
endmodule
