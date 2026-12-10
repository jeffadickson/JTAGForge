# JTAGForge

JTAGForge is an open-source, clean-room (MIT) IEEE 1149.1 / 1149.6 boundary-scan,
board bring-up, copper-verification and external-chip test suite for `.NET 11` / `C# 15`.

It controls pins of FPGAs and MCUs through BSDL-described boundary-scan cells and tests
copper connections to non-JTAG devices such as SPI NOR/NAND flash and ONFI NAND.

## Quickstart

```powershell
git clone --recursive https://github.com/jeffadickson/JTAGForge.git
cd JTAGForge
dotnet build JTAGForge.slnx -c Release
dotnet run --project src/JTAGForge.Cli -c Release -- info --json
```

## Status

Phase 0: contracts, safety fence, Cameo-JTAG hermetic preflight, shared command registry, CLI and a
read-only-by-default MCP server.

Phase 1: clean-room BSDL lexer/parser/cell graph, bit-accurate boundary-scan chain simulator, chain
discovery, SAMPLE, safe EXTEST arming (PRELOAD before EXTEST) and single-batch fence-checked EXTEST.

Phase 2 & 3: clean-room netlist importers (PCBForge JSON, IPC-D-356, KiCad S-expression) and
`NetlistSafetyCompiler`; batched BSDL bus drivers (`BsdlSpiBus`, `BsdlNand8Bus`, `BsdlI2cBus`) with
headless `.fst` waveform export; external-chip copper verifiers (JEDEC SPI NOR + SFDP, SPI NAND,
8-bit parallel ONFI NAND + CRC-16, I2C scanner); fault-injecting `VirtualPcbBoard`; and shared
CLI, SDK, and MCP command wiring.

Phase 4: Cameo-JTAG bus and device host bindings (`jtag.spi`, `jtag.nand8`, `jtag.i2c`,
`jtag.scan_chain`, `jtag.sample_pins`, `jtag.check_netlist_safety`), compile-time `SharpUnits`
dimension-checked timing (`jtag.configure_timing`), declarative `@board`/`@safety`/`@test`/`@req`
annotations, static `jtag.d.tl` prelude, hermetic simulated preflight, and `cameo.run` across CLI/SDK/MCP.

Phase 5: multi-TAP simultaneous `EXTEST` / `SAMPLE` in `JtagChainSession`; interconnect ATPG
(Modified Counting, True/Complement, Walking-1, Walking-0) with pin-exact fault diagnosis
(stuck-at-0/1, multi-fanout opens, wired-AND/OR bridge shorts); zero-netlist `discover-nets`,
`buzz`, and `golden-capture` / `golden-diff`; clean-room SVF parser and interconnect-plan SVF
exporter; 2-TAP `VirtualInterconnectBoard`; and shared CLI/SDK/MCP wiring.

Phase 5.5: SPI Modes 0–3 & 3-wire receive-only SPI, generic fence-checked `BsdlGpioBus`,
`FlashWrite`-gated `SpiNorProgrammer` & `SpiNandProgrammer` with writable virtual flash models,
virtual TI `ADC12S101`, and pluggable Cameo-JTAG `chips/` modules (`adc12s101.cameo`,
`at24_eeprom.cameo`, `spi_nor_flash.cameo`, plus workspace-local custom chips).

Phase 6: real hardware and network JTAG transport wiring via `FPGALoader` (`ftdi://`, `ftdi-legacy://`,
`ch347://`, `dirtyjtag://`, `xvc://`, `rbb://`, `usb://auto`), `probe.scan`, vendor `--bsdl` and
`--board-file` loading, `boards/tang-primer-20k-dock.json` (LEDs, buttons, clock/DDR3 safety fence),
`jtag.sleep(ms)` / `jtag.pin_alias(...)`, and `examples/tang20k_led_cycle.cameo`.

All Phase 1–6 automated test runs are **simulated virtual-PCB and loopback-TCP XVC evidence**;
physical Tang Primer 20K Dock bench verification requires supplying the official vendor Gowin
`GW2A-LV18PG256` `.bsd` file via `--bsdl`.
See [Architecture](architecture.md), [Cameo-JTAG Guide](cameo-jtag-guide.md), [Device Library](device-library.md), [CLI & MCP](cli-and-mcp.md), and [Requirements](requirements.md).
