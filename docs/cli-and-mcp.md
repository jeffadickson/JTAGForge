# CLI & MCP Reference

```text
jtagforge info [--json]
jtagforge preflight <script.cameo> [--simulate] [--inject-fault <spec>] [--fst <file>] [--json]
jtagforge run <script.cameo> [--board copper-bench] [--enable-extest] [--inject-fault <spec>] [--fst <file>] [--json]
jtagforge cameo prelude
jtagforge bsdl parse <file.bsd> [--json]
jtagforge chain scan [--json]
jtagforge pin sample [--tap N] [--json]
jtagforge netlist safety <pcbforge|ipc356|kicad> <file> <refdes> [--json]
jtagforge copper spi-nor|spi-nand|onfi-nand|i2c-scan [--enable-extest] [--inject-fault <spec>] [--fst <file>] [--json]
jtagforge mcp [--board copper-bench] [--simulate] [--enable-extest] [--enable-flash-write]
```

`jtagforge mcp` speaks JSON-RPC 2.0 over stdio. Machine-readable output goes to stdout
only; diagnostics go to stderr. The probe endpoint is fixed at startup, and the server is
read-only unless `--enable-extest` or `--enable-flash-write` is passed.

Tools: `system.info`, `cameo.preflight`, `cameo.run`, `pin.check_safety`, `bsdl.parse`, `chain.scan`,
`pin.sample`, `netlist.safety_check`, `copper.verify_spi_nor`, `copper.verify_spi_nand`,
`copper.verify_onfi_nand`, `copper.scan_i2c`.

## Phase 1 commands

| Command | Capability | Description |
|---|---|---|
| `bsdl.parse` | ReadOnly | Parse and validate BSDL text (`source`) or a `.bsd`/`.bsdl` file (`path`). Over MCP the file must be inside the server's workspace root. |
| `chain.scan` | ReadOnly | Reset the pinned probe's chain and discover devices by IDCODE/BYPASS, matching a BSDL catalog. |
| `pin.sample` | ReadOnly | Load SAMPLE on one device (`tap`, default 0) and read its pins. No pin is driven. |

## Phase 2 & 3 commands

| Command | Capability | Description |
|---|---|---|
| `netlist.safety_check` | ReadOnly | Parse a board netlist (`pcbforge`, `ipc356`, or `kicad`) and derive locked pins/nets for `refdes`. |
| `copper.verify_spi_nor` | ExtestDrive | Verify SPI NOR copper connectivity (idle MISO, JEDEC ID, status, SFDP). Optional `fault` (simulated probes only) and `fstPath` (confined to workspace root, `.fst` only). |
| `copper.verify_spi_nand` | ExtestDrive | Verify SPI NAND copper connectivity (reset, JEDEC ID, status). Optional `fault` on simulated probes. |
| `copper.verify_onfi_nand` | ExtestDrive | Verify 8-bit parallel ONFI NAND copper connectivity (reset, `R/B#`, `"ONFI"`, ID, status, CRC-16). Optional `fault` on simulated probes. |
| `copper.scan_i2c` | ExtestDrive | Verify idle `SCL`/`SDA` pull-ups and scan 7-bit I2C addresses. Optional `fault` on simulated probes. |
| `cameo.preflight` | ReadOnly | Type-check and hermetically run a Cameo-JTAG script; pass `simulate=true` to dry-run against an ephemeral virtual PCB. |
| `cameo.run` | ExtestDrive | Type-check and execute a Cameo-JTAG script against the startup-pinned probe with optional `.fst` export confined to workspace root. |

By default `jtagforge mcp` pins `simulated://tang-primer-20k`; pass `--board copper-bench`
to pin `simulated://copper-bench` (and `--enable-extest` to allow `copper.*` tools). The
bench BSDLs (`gw2a_18_pg256_bench.bsd` and `fpga_copper_bench.bsd`) are clean-room
hand-written models, not vendor files. All current evidence is **simulated**, not physical
bench hardware results.
