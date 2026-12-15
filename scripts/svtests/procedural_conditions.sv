module t #(parameter IMAGE="");
  initial begin
    if (IMAGE != "") $stop;
    if ("other" == IMAGE) $stop;
    if ((5'b10110 << 2) != 5'b11000) $stop;
    if ((3'sb111 >>> 3) != -1) $stop;
    if ((4'b0010 <-> 4'b1000) != 1) $stop;
    $display("predicate widths verified");
    $finish;
  end
endmodule
