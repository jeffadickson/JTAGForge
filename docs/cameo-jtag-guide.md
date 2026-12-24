# Cameo-JTAG Language Guide

Cameo-JTAG embeds **Cameo 1.0** (`Cameo-script`) in its strictly deterministic hermetic
profile (zero host filesystem or network access) and exposes the strongly typed `jtag`
host module with compile-time `SharpUnits` physical dimension checking, native
`Result<T, JtagErrorInfo>` error handling, and declarative `@board` / `@safety` / `@test` / `@req`
annotations.

Run `jtagforge cameo prelude` to emit the static `jtag.d.tl` type declaration prelude.

## Annotations

```cameo
@board("copper-bench")
@safety(forbid = "PWR_EN,M1")
@test("spi_nor_copper", req = "JF-DEV-002")
```

`@safety` restrictions are merged monotonically into the host `PinSafetyPolicy` before
execution begins (scripts can narrow the fence, never widen it).

## `jtag` Host Module

| Function | Capability | Purpose |
|---|---|---|
| `jtag.version()` | ReadOnly | JTAGForge version string |
| `jtag.is_pin_allowed(pin)` | ReadOnly | Whether the active safety fence allows driving `pin` |
| `jtag.forbid_pin(pin)` | ReadOnly | Monotonically adds `pin` to the active safety fence |
| `jtag.pin_alias(name)` | ReadOnly | Resolves board pin aliases from `--board-file` (e.g. `led0` → `L16`) |
| `jtag.sleep(delay)` | ReadOnly | Compile-time `SharpUnits` delay (e.g. `150ms`; no-op in simulation, real wait on hardware) |
| `jtag.configure_timing(tckHz, ioVoltageV, timeoutMs)` | ReadOnly | Dimension-checked `SharpUnits` timing/voltage setup (e.g. `10MHz, 3.3V, 250ms`) |
| `jtag.check_netlist_safety(format, source, refDes)` | ReadOnly | Parses a netlist (`pcbforge`/`ipc356`/`kicad`) and merges locked pins into the active fence |
| `jtag.scan_chain()` | ReadOnly | Discovers TAP devices by IDCODE/BYPASS |
| `jtag.sample_pins(tapIndex?)` | ReadOnly | Samples boundary register pins without driving |
| `jtag.spi(csN, sck, mosi, miso, tapIndex?, mode?)` | ExtestDrive | Opens a fence-checked `CameoSpiBus` (Modes `0..3`; pass `""` for `mosi` on 3-wire chips like `ADC12S101`). Supports `transfer`, `verify_nor`, `verify_nand`, `read_nor`, `read_nand_page`, plus `FlashWrite`-gated `program_nor` and `program_nand_page`. |
| `jtag.nand8(ceN, cle, ale, weN, reN, rbN, ioPins, tapIndex?)` | ExtestDrive | Opens a fence-checked `CameoNand8Bus` (`send_command`, `send_address`, `read_bytes`, `sample_ready_busy`, `verify_onfi`, `geometry`, `read`, `deselect`, plus `FlashWrite`-gated `erase`, `program` and `write_bytes`) |
| `jtag.i2c(scl, sda, tapIndex?)` | ExtestDrive | Opens a fence-checked `CameoI2cBus` (`sample_idle`, `probe`, `write_read`, `scan`, `memory`) |
| `jtag.parallel(ceN, oeN, weN, addressPins, dataPins, tapIndex?)` | ExtestDrive | Opens a `CameoParallelBus` for SRAM, FRAM or MRAM (`find_line_faults`, `read_words`, `memory`, plus `FlashWrite`-gated `write_words`) |
| `jtag.chips()` | ReadOnly | Lists the chips in the board file |
| `jtag.check_chips(chip?)` | ExtestDrive | Read-only copper check of every described chip, or one |
| `jtag.chip_spi(name)` / `chip_nand8()` / `chip_i2c(name?)` / `chip_parallel(name)` | ExtestDrive | Opens a described chip's bus without repeating its pins |
| `jtag.require_flash_write()` | ReadOnly | Fails unless the run may change stored data; call it in your own drivers before a write |
| `jtag.gpio(tapIndex?)` | ExtestDrive | Opens a fence-checked `CameoGpioBus` (`write_pin`, `release_pin`, `read_pin`, `pulse_pin`) for arbitrary straps, resets, muxes, and custom chips |
| `jtag.assert_true` / `assert_eq` / `assert_bytes_eq` | ReadOnly | Records structured test assertions with source file/line provenance |

## Chips from the board file

When the board file describes chips, every bus a script opens on that device keeps the selects of all the *other* described chips
high, even if the script names raw pins. A GPIO bus does the same until the script writes or releases such a pin. A DAC on a
shared SPI bus therefore sees no traffic unless the script names the DAC's own select pin.

`bus.memory(...)` gives `check`, `read`, `write` and `test`. `test` puts the original contents back even if the script runs out
of steps. Raw calls (`transfer`, `write_read`, `send_command`) need only `ExtestDrive` and can send any command, including a
write, so review scripts that use them.

## Pluggable `chips/` Library

| Module | Chips | Beyond check, read, write and test |
|---|---|---|
| `spi_nor_flash` | SPI NOR | Sector, 32K, 64K and chip erase, status registers, unique ID, SFDP, power-down |
| `spi_nand_flash` | SPI NAND, 2048-byte pages | Features, unlock, block erase, page program, ECC status, bad blocks |
| `onfi_nand` | 8-bit parallel NAND | Geometry, erase, program, spare area, unique ID, features, bad blocks |
| `spi_sram`, `spi_fram`, `spi_mram`, `spi_eeprom` | Serial memories | SRAM modes; status, block protection; FRAM and MRAM sleep |
| `spi_psram` | PSRAM | ID and reset only: it loses data at boundary-scan speed |
| `i2c_memory` | I2C SRAM, FRAM, EEPROM up to 64 KiB | |
| `parallel_memory` | 8 or 16-bit SRAM, FRAM, MRAM | Stuck and shorted lines |
| `adc12s101` | ADC | Raw, volts, averaged |
| `mcp4921`, `mcp4725` | DACs | **These change the output voltage.** Never used by the checks |
| `at24_eeprom` | Small I2C EEPROM | Example driver built from raw transfers; writes do not need `FlashWrite` |

Users can author new external-chip drivers in pure `.cameo` modules without recompiling C#.
Built-in modules in `chips/` and user modules placed under `<workspace>/chips/*.cameo`
are resolved hermetically via `import { ... } from "chips/adc12s101"`.

## Running scripts from Python and C++

Both start `jtagforge run <script> ... --json` and read the report: see `examples/python/run_script.py` and
`examples/cpp/run_script.cpp`. The program exits with 0 when the script ran, even if an assertion failed, so check
`allAssertionsPassed`. It exits with 1, and prints `code` and `message`, when the script could not run.

See also `examples/board_check.cameo` (read-only check), `examples/chip_drivers.cameo` (every driver; writes),
`examples/copper_bringup.cameo` and `examples/adc12s101_and_chips.cameo`. All
current Cameo-JTAG verification is **simulated virtual-PCB evidence**, not physical
Tang Primer 20K Dock bench results.
