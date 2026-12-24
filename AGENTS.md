# Frontend port parity

For each frontend change inspect C++, C# and Rust. Implement equivalent
behavior in all three ports with matching regression cases. If any port must
be deferred, open a GitHub issue identifying the missing behavior, affected
port, reproducer and acceptance criteria. Record the issue link in the handoff.
Language-specific build or test-harness work should explain which ports
already have the required behavior.

While C# (`csharp/`) remains the active M10 target and C++ (`cpp/`) and Rust
(`rust/`) remain paused, track deferred cross-port parity against C# in issue
`#58` and follow the phased roadmap documented in
[`CPP-RUST-PARITY-PLAN.md`](CPP-RUST-PARITY-PLAN.md) once those targets reopen.
