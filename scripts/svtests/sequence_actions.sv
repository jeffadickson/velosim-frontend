// A fresh execution of inc must see the updates from earlier actions.
// The zero-weight action would corrupt the result if it ever ran.
module t;
  int x;
  initial begin
    x = 0;
    randsequence (main)
      main : inc loop choose check inc;
      inc : { x = x + 1; };
      loop : repeat (3) inc;
      choose : times := 1 | wrong := 0;
      times : { x = x * 2; };
      wrong : { x = -100; };
      check : if (x == 8) inc else wrong;
    endsequence
    if (x != 10) $stop;
    $display("sequence actions 10");
    $finish;
  end
endmodule
