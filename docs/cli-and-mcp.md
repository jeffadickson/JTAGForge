# CLI & MCP Reference

```text
jtagforge info [--json]
jtagforge probe scan [--json]
jtagforge preflight <script.cameo> [--simulate] [--inject-fault <spec>] [--fst <file>] [--json]
jtagforge run <script.cameo> [--probe <uri>] [--bsdl <file.bsd>] [--board-file <file.json>] [--clock-hz <hz>] [--board copper-bench|tang-primer-20k-dock] [--enable-extest] [--enable-flash-write] [--inject-fault <spec>] [--fst <file>] [--json]
jtagforge cameo prelude
jtagforge bsdl parse <file.bsd> [--json]
jtagforge chain scan [--json]
jtagforge pin sample [--tap N] [--json]
jtagforge netlist safety <pcbforge|ipc356|kicad> <file> <refdes> [--json]
jtagforge copper spi-nor|spi-nand|onfi-nand|i2c-scan [--enable-extest] [--inject-fault <spec>] [--fst <file>] [--json]
jtagforge flash program-nor --address <addr> --hex <bytes> [--no-erase] [--enable-extest --enable-flash-write] [--json]
jtagforge flash program-nand --page <page> [--column <col>] --hex <bytes> [--no-erase] [--enable-extest --enable-flash-write] [--json]
jtagforge atpg run [--algorithm modified_counting|true_complement|walking1|walking0] [--enable-extest] [--inject-fault <spec>] [--svf-out <file>] [--json]
jtagforge atpg discover-nets [--enable-extest] [--inject-fault <spec>] [--json]
jtagforge atpg buzz <pin> [--tap N] [--cycles N] [--enable-extest] [--inject-fault <spec>] [--json]
jtagforge atpg golden-capture [--include-connectivity] [--enable-extest] [--json]
jtagforge atpg golden-diff <golden.json> <candidate.json> [--json]
jtagforge svf parse <file.svf> [--json]
jtagforge mcp [--board copper-bench|interconnect-bench] [--simulate] [--enable-extest] [--enable-flash-write]
```

`jtagforge mcp` speaks JSON-RPC 2.0 over stdio. Machine-readable output goes to stdout
only; diagnostics go to stderr. The probe endpoint is fixed at startup, and the server is
read-only unless `--enable-extest` or `--enable-flash-write` is passed.

Tools: `system.info`, `cameo.preflight`, `cameo.run`, `pin.check_safety`, `bsdl.parse`, `chain.scan`,
`pin.sample`, `netlist.safety_check`, `copper.verify_spi_nor`, `copper.verify_spi_nand`,
`copper.verify_onfi_nand`, `copper.scan_i2c`, `atpg.run`, `atpg.discover_nets`, `atpg.buzz`,
`atpg.golden_capture`, `atpg.golden_diff`, `svf.parse`, `flash.program_nor`, `flash.program_nand`, `probe.scan`.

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
| `atpg.run` | ExtestDrive | Generate and execute interconnect ATPG vectors (Modified Counting, True/Complement, Walking-1/0), diagnose faults, and optionally export workspace-confined `.svf`. |
| `atpg.discover_nets` | ExtestDrive | Zero-netlist safe walking-1/0 probing to discover JTAG-to-JTAG nets across the scan chain. |
| `atpg.buzz` | ExtestDrive | Safely toggle one boundary-scan pin and report all correlated pins across the scan chain. |
| `atpg.golden_capture` | ReadOnly / ExtestDrive | Capture a golden board signature (read-only `SAMPLE` baseline; active connectivity requires `ExtestDrive`). |
| `atpg.golden_diff` | ReadOnly | Compare a candidate board signature against a golden board signature. |
| `svf.parse` | ReadOnly | Parse and validate SVF text (`source`) or a workspace-confined `.svf` file (`path`). |
| `flash.program_nor` | ExtestDrive + FlashWrite | Erase (optional), program, and byte-verify JEDEC SPI NOR flash. |
| `flash.program_nand` | ExtestDrive + FlashWrite | Erase block (optional), program page, and byte-verify SPI NAND flash. |
| `probe.scan` | ReadOnly | Scan local USB buses for recognized JTAG probes (`ftdi://`, `ch347://`, `dirtyjtag://`). |

## Running on a physical Tang Primer 20K Dock (Phase 6)

1. Download the official vendor Gowin `GW2A-LV18PG256` `.bsd` file from Gowin's support database or Gowin EDA install.
2. Verify USB probe detection and chain IDCODE (`0x0000081B`):
   ```text
   jtagforge probe scan --json
   jtagforge chain scan --probe ftdi://ft2232/A --bsdl <GW2A-LV18PG256.bsd> --json
   ```
3. Cycle the 6 active-low user LEDs (`L16, L14, N14, N16, A13, C13`) with the 27 MHz clock (`H11`) and DDR3 pins locked in the safety fence:
   ```text
   jtagforge run examples/tang20k_led_cycle.cameo --probe ftdi://ft2232/A --bsdl <GW2A-LV18PG256.bsd> --board-file boards/tang-primer-20k-dock.json --enable-extest
   ```

By default `jtagforge mcp` pins `simulated://tang-primer-20k`; pass `--board copper-bench`
to pin `simulated://copper-bench` (and `--enable-extest` to allow `copper.*` tools). The
bench BSDLs (`gw2a_18_pg256_bench.bsd` and `fpga_copper_bench.bsd`) are clean-room
hand-written models, not vendor files. All current evidence is **simulated**, not physical
bench hardware results.
