// A specialized callback may use another specialization of its own
// template. The base callback is shared by all variants of a given T.
class Root; endclass
class Derived extends Root; endclass
class Row; endclass
class Family #(type T=Root, type CB=Root);
  static int count;
  static function int step();
    count=count+1;
    return count;
  endfunction
  static function int base_step();
    return Family#(T,Root)::step();
  endfunction
endclass
module t;
  initial begin
    if (Family#(Row,Derived)::base_step()!=1) $stop;
    if (Family#(Row,Root)::step()!=2) $stop;
    if (Family#(Row,Derived)::step()!=1) $stop;
    if (Family#(Root,Root)::step()!=1) $stop;
    if (Family#(Row,Derived)::base_step()!=3) $stop;
    $display("callback identity 5");
    $finish;
  end
endmodule
