// Preserve declaration order, width and signedness across storage kinds.
module top(input logic signed [7:0] a, output logic [3:0] b);
    assign b = a[3:0];
endmodule
