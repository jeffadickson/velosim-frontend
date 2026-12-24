// Recursive expansion needs a runtime production stack. Reject without
// treating an unexpanded production as a successful empty statement.
module t;
  initial randsequence (start)
    start : other;
    other : start;
  endsequence
endmodule
