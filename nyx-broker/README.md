# Nyx broker client

```text
trureturing-nyx-broker pools
trureturing-nyx-broker ask BRIEF OUT
```

This standalone Unix executable uses the installed `nyxid` for the broker proxy. Build it from this directory with `cargo build --locked --release`, or install it with `cargo install --locked --path .`. At runtime it needs the binary and a working NyxID session.

`pools` lists the broker pools and marks the pool that `ask` would use. The default is the active pool with the most online workers, breaking ties by listing order. Set `NYX_POOL` to name an eligible pool or `NYX_CLI` to select the NyxID executable. An explicit relative executable is resolved from the invocation directory.

`ask` takes a UTF-8 brief and writes `OUT.request.json`, `OUT.stream`, `OUT.stderr`, and finally `OUT.status.json`. It replaces previous artifacts at those paths and writes the UTF-8 answer to `OUT` only on completion. Each reconnect sends the same request to the chosen pool and replaces the captured stream and carrier stderr. `NYX_RECONNECT_ATTEMPTS` controls the number of reconnects after the initial attempt and accepts 0 through 100, with a default of 100. The final stdout line begins with `NYX_RESULT`. Both commands return 0 on success, 1 for a broker or incomplete result, and 2 for usage or local I/O errors.

`cargo test --locked` exercises the stream, terminal policy and executable. Run `python3 -I -B tests/original_parity.py target/debug/trureturing-nyx-broker` to replay the 26 pinned Tools #226 contracts and compare original and native artifacts using a local fake carrier. Pass `--original-dir DIR` to select the pinned original files from an extracted release. The production terminal policy is verified directly with Verus 0.2026.11.22.1ce6a59 using `verus --crate-type=lib --no-cheating --no-external-by-default --compile src/policy.rs -o TARGET/nyx-policy.rlib`.
