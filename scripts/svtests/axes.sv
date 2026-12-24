// Equal width with opposite indexing must remain distinguishable.
module top(input logic [0:7] a, output logic [7:0] b);
    assign b = a;
endmodule
