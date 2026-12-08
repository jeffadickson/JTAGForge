# CLI & MCP Reference

```text
jtagforge info [--json]
jtagforge preflight <script.cameo> [--json]
jtagforge bsdl parse <file.bsd> [--json]
jtagforge chain scan [--json]
jtagforge pin sample [--tap N] [--json]
jtagforge mcp [--simulate] [--enable-extest] [--enable-flash-write]
```

`jtagforge mcp` speaks JSON-RPC 2.0 over stdio. Machine-readable output goes to stdout
only; diagnostics go to stderr. The probe endpoint is fixed at startup, and the server is
read-only unless `--enable-extest` or `--enable-flash-write` is passed.

Tools: `system.info`, `cameo.preflight`, `pin.check_safety`, `bsdl.parse`, `chain.scan`, `pin.sample`.

## Phase 1 commands

| Command | Capability | Description |
|---|---|---|
| `bsdl.parse` | ReadOnly | Parse and validate BSDL text (`source`) or a `.bsd`/`.bsdl` file (`path`). Over MCP the file must be inside the server's workspace root. |
| `chain.scan` | ReadOnly | Reset the pinned probe's chain and discover devices by IDCODE/BYPASS, matching a BSDL catalog. |
| `pin.sample` | ReadOnly | Load SAMPLE on one device (`tap`, default 0) and read its pins. No pin is driven. |

All three run against the startup-pinned simulated Tang Primer 20K bench model. The bench
BSDL (`src/JTAGForge.Tap/Bench/gw2a_18_pg256_bench.bsd`) is hand-written, not a vendor file;
use the vendor BSDL for real hardware. Results here are simulated evidence, not bench results.
