module t;
  int calls;
  int lo, hi;
  function automatic int probe();
    calls++;
    return -2;
  endfunction
  initial begin
    lo=-4; hi=2000;
    case (probe()) inside
      [5:-10]: $stop;
      [lo:hi]: if (calls != 1) $stop;
      default: $stop;
    endcase
    case (4'b1011) inside
      4'b1x?1: $display("ordered");
      default: $stop;
    endcase
    $finish;
  end
endmodule
