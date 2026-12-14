// Elaboration must resolve both ranges from the same parameter.
module top #(parameter int W=13)(input logic [W-1:0] a, output logic signed [W-1:0] b);
    assign b = a;
endmodule
