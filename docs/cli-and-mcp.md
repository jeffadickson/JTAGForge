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
jtagforge copper all [--chip <name>] [--enable-extest] [--inject-fault <spec>] [--json]
jtagforge memory read --chip <name> [--address <a>] --length <n> [--enable-extest] [--json]
jtagforge memory write --chip <name> --address <a> --hex <bytes>|--file <image.bin> [--enable-extest --enable-flash-write] [--json]
jtagforge memory test --chip <name> [--address <a>] [--length <n>] [--enable-extest --enable-flash-write] [--json]
jtagforge flash program-nor --address <addr> --hex <bytes> [--no-erase] [--enable-extest --enable-flash-write] [--json]
jtagforge flash program-nand --page <page> [--column <col>] --hex <bytes> [--no-erase] [--unlock] [--ignore-bad-blocks] [--enable-extest --enable-flash-write] [--json]
jtagforge flash read-onfi --page <p> --length <n> [--column <c>] [--include-spare] [--out <file.bin>] [--enable-extest] [--json]
jtagforge flash erase-onfi --block <b> [--count <n>] [--ignore-bad-blocks] [--enable-extest --enable-flash-write] [--json]
jtagforge flash program-onfi --page <p> [--column <c>] --hex <bytes>|--file <image.bin> [--include-spare] [--no-erase] [--ignore-bad-blocks] [--enable-extest --enable-flash-write] [--json]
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
`copper.verify_onfi_nand`, `copper.scan_i2c`, `copper.check_all`, `memory.read`, `memory.write`, `memory.test`, `atpg.run`, `atpg.discover_nets`, `atpg.buzz`,
`atpg.golden_capture`, `atpg.golden_diff`, `svf.parse`, `flash.program_nor`, `flash.program_nand`,
`flash.read_onfi_nand`, `flash.erase_onfi_nand`, `flash.program_onfi_nand`, `probe.scan`.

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
| `copper.check_all` | ExtestDrive | Check every described chip, or one (`chip`), using only reads. A faulty chip is listed in the result, not returned as an error; the CLI then exits with code 1. |
| `memory.read` | ExtestDrive | Read `length` bytes at `address` from an SPI, I2C or parallel SRAM, FRAM, MRAM or EEPROM (`chip`), up to 64 KiB. |
| `memory.write` | ExtestDrive + FlashWrite | Write (`hexData` or workspace `path`) and verify. The wiring is checked first. |
| `memory.test` | ExtestDrive + FlashWrite | Write and check a pattern and its complement over `length` bytes (default 32, at most 256), then restore the contents. On parallel memories this also proves every address line and write enable. |
| `cameo.preflight` | ReadOnly | Type-check and hermetically run a Cameo-JTAG script; pass `simulate=true` to dry-run against an ephemeral virtual PCB. |
| `cameo.run` | ExtestDrive | Type-check and execute a Cameo-JTAG script against the startup-pinned probe with optional `.fst` export confined to workspace root. |
| `atpg.run` | ExtestDrive | Generate and execute interconnect ATPG vectors (Modified Counting, True/Complement, Walking-1/0), diagnose faults, and optionally export workspace-confined `.svf`. |
| `atpg.discover_nets` | ExtestDrive | Zero-netlist safe walking-1/0 probing to discover JTAG-to-JTAG nets across the scan chain. |
| `atpg.buzz` | ExtestDrive | Safely toggle one boundary-scan pin and report all correlated pins across the scan chain. |
| `atpg.golden_capture` | ReadOnly / ExtestDrive | Capture a golden board signature (read-only `SAMPLE` baseline; active connectivity requires `ExtestDrive`). |
| `atpg.golden_diff` | ReadOnly | Compare a candidate board signature against a golden board signature. |
| `svf.parse` | ReadOnly | Parse and validate SVF text (`source`) or a workspace-confined `.svf` file (`path`). |
| `flash.program_nor` | ExtestDrive + FlashWrite | Erase (optional), program, and byte-verify JEDEC SPI NOR flash. |
| `flash.program_nand` | ExtestDrive + FlashWrite | Erase block (optional), program page, and byte-verify SPI NAND flash. A write-protected part is refused unless `unlock=true`; many parts power up protected. It then stays unlocked until power-off. A block marked bad is refused unless `ignoreBadBlocks=true`. |
| `flash.read_onfi_nand` | ExtestDrive | Read raw bytes (`page`, `column`, `length`, `includeSpare`) from parallel ONFI NAND as hex, or into a new workspace file (`outPath`; required above 64 KiB). |
| `flash.erase_onfi_nand` | ExtestDrive + FlashWrite | Erase parallel ONFI NAND blocks (`block`, `count`). Marked bad blocks are refused unless `ignoreBadBlocks=true`. |
| `flash.program_onfi_nand` | ExtestDrive + FlashWrite | Program and verify raw data (`hexData` or workspace `path`) from `page`/`column`. Erases every touched block first unless `erase=false`. |
| `probe.scan` | ReadOnly | Scan local USB buses for recognized JTAG probes (`ftdi://`, `ch347://`, `dirtyjtag://`). |

## Testing and programming chips on your own board

1. Copy `boards/copper-bench-example.json` and replace the pins with those from your schematic. Describe only the chips
   you have. Pins may be package pins, BSDL port names or `pinAliases`. Use `hold` for pins that must stay high or low,
   such as `WP#`, `HOLD#` or the chip select of another chip on the same bus.
2. Check the wiring of every chip, which writes nothing (see `docs/device-library.md` for what is read):
   ```text
   jtagforge copper all --probe usb://auto --bsdl <device.bsd> --board-file <board.json> --enable-extest
   ```
3. Program an image and verify it. This erases every block the image touches, including pages the image does not cover:
   ```text
   jtagforge flash program-onfi --page 0 --file image.bin --probe usb://auto --bsdl <device.bsd> --board-file <board.json> --enable-extest --enable-flash-write
   ```

List every chip on a shared bus, including ones you cannot test. All described chips other than the one in use are held
deselected, so a DAC on the same clock and data lines ignores the traffic. The hold starts with the first scan, just after
the pins are released, so a chip select still needs a pull-up to be safe throughout.

Before any pin is driven, the scan chain must hold exactly the declared device, matching the BSDL IDCODE and
`expectedIdCodeHex` (the revision nibble of the latter is ignored). The board file describes a single-device chain.
Wiring errors are reported at startup. The chain is reset after each command so no pin stays driven.

NAND data is raw: no ECC is generated or applied, and bad blocks are refused rather than skipped. To store data that a
boot ROM or file system will read, build an image that already contains its ECC and pass `--include-spare`. Verification
is exact, so on a worn part a single flipped bit fails it.

## Running on a physical Tang Primer 20K Dock (Phase 6)

1. Get the official Gowin `GW2A-LV18PG256` `.bsd` file (login needed, not part of Gowin EDA) and put libusb on `PATH`; [How to pick up this work](CONTINUE.md) has the steps.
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
hand-written models, not vendor files. Never use them on a real board. All current evidence is **simulated**, except that
the IDCODE `0x0000081B` was read from a physical Tang Primer 20K Dock.
