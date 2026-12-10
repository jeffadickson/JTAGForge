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
| `jtag.configure_timing(tckHz, ioVoltageV, timeoutMs)` | ReadOnly | Dimension-checked `SharpUnits` timing/voltage setup (e.g. `10MHz, 3.3V, 250ms`) |
| `jtag.check_netlist_safety(format, source, refDes)` | ReadOnly | Parses a netlist (`pcbforge`/`ipc356`/`kicad`) and merges locked pins into the active fence |
| `jtag.scan_chain()` | ReadOnly | Discovers TAP devices by IDCODE/BYPASS |
| `jtag.sample_pins(tapIndex?)` | ReadOnly | Samples boundary register pins without driving |
| `jtag.spi(csN, sck, mosi, miso, tapIndex?)` | ExtestDrive | Opens a fence-checked `CameoSpiBus` (`transfer`, `sample_idle_miso`, `verify_nor`, `verify_nand`) |
| `jtag.nand8(ceN, cle, ale, weN, reN, rbN, ioPins, tapIndex?)` | ExtestDrive | Opens a fence-checked `CameoNand8Bus` (`send_command`, `send_address`, `read_bytes`, `sample_ready_busy`, `verify_onfi`) |
| `jtag.i2c(scl, sda, tapIndex?)` | ExtestDrive | Opens a fence-checked `CameoI2cBus` (`sample_idle`, `probe`, `write_read`, `scan`) |
| `jtag.assert_true` / `assert_eq` / `assert_bytes_eq` | ReadOnly | Records structured test assertions with source file/line provenance |

See `examples/copper_bringup.cameo` for a complete end-to-end bring-up script. All
current Cameo-JTAG verification is **simulated virtual-PCB evidence**, not physical
Tang Primer 20K Dock bench results.
