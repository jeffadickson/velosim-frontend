// Scalar ports have no explicit packed range.
module top(input logic ready, output logic valid);
    assign valid = ready;
endmodule
