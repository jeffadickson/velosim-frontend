// A packed matrix retains two dimensions even with a flat consumer.
module top(input logic [1:0][3:0] lanes, output logic [7:0] word);
    assign word = lanes;
endmodule
