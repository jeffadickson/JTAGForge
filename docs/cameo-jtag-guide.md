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
| `jtag.nand8(ceN, cle, ale, weN, reN, rbN, ioPins, tapIndex?)` | ExtestDrive | Opens a fence-checked `CameoNand8Bus` (`send_command`, `send_address`, `read_bytes`, `sample_ready_busy`, `verify_onfi`) |
| `jtag.i2c(scl, sda, tapIndex?)` | ExtestDrive | Opens a fence-checked `CameoI2cBus` (`sample_idle`, `probe`, `write_read`, `scan`) |
| `jtag.gpio(tapIndex?)` | ExtestDrive | Opens a fence-checked `CameoGpioBus` (`write_pin`, `release_pin`, `read_pin`, `pulse_pin`) for arbitrary straps, resets, muxes, and custom chips |
| `jtag.assert_true` / `assert_eq` / `assert_bytes_eq` | ReadOnly | Records structured test assertions with source file/line provenance |

## Pluggable `chips/` Library

Users can author new external-chip drivers in pure `.cameo` modules without recompiling C#.
Built-in modules in `chips/` (`chips/adc12s101.cameo`, `chips/at24_eeprom.cameo`,
`chips/spi_nor_flash.cameo`) and user modules placed under `<workspace>/chips/*.cameo`
are resolved hermetically via `import { ... } from "chips/adc12s101"`.

See `examples/copper_bringup.cameo` and `examples/adc12s101_and_chips.cameo`. All
current Cameo-JTAG verification is **simulated virtual-PCB evidence**, not physical
Tang Primer 20K Dock bench results.
