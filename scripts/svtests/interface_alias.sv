interface chan #(parameter W=3)();
  typedef logic [W-1:0] word_t;
endinterface
module sink(chan pins[5:4]);
  localparam type sample_t = pins[4].word_t;
  sample_t payload;
  initial if ($bits(payload)!=11) $fatal;
endmodule
module t;
  chan #(.W(7)) narrow();
  chan #(.W(11)) wide[0:1]();
  localparam type item_t = narrow.word_t;
  item_t item;
  sink consume(wide);
  initial begin
    if ($bits(item)!=7) $fatal;
    #1;
    $display("checked specialized interface aliases");
    $finish;
  end
endmodule
