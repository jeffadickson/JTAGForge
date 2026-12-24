# JTAGForge System & Software Requirements (ReqForge Format)

## 1. BSDL & Scan-Chain Foundation

r[JF-BSDL-001@v1]
JTAGForge shall parse IEEE 1149.1 and IEEE 1149.6 BSDL files into a deterministic, immutable `BsdlModel` containing TAP instructions, `IDCODE` bitmasks, package pin-to-port mappings, and every `BOUNDARY_REGISTER` cell's type, function, safe value, control cell index, and disable value.

r[JF-BSDL-002@v1]
JTAGForge shall validate every parsed `BsdlModel` using `RailwayForge.ValidationBag` and reject malformed, truncated, or semantically inconsistent BSDL files (including out-of-range control cell references, duplicate cell indices, or missing mandatory `BYPASS`/`SAMPLE`/`EXTEST` opcodes) with actionable line/column diagnostics before any hardware operation is scheduled.

r[JF-TAP-001@v1]
The TAP controller engine shall implement the complete 16-state IEEE 1149.1 state machine, auto-discover arbitrary multi-device scan chains via `IDCODE` and `BYPASS` length probing, and automatically place non-targeted devices into `BYPASS` (or `HIGHZ`/`CLAMP` when configured) with exact header/trailer padding.

r[JF-TAP-002@v1]
JTAGForge shall batch consecutive BSR/IR/DR shifts into contiguous transport transactions (`IBatchedJtagTransport`) across FTDI MPSSE, CH347, CMSIS-DAP, J-Link, DirtyJTAG, XVC, OpenOCD Remote Bitbang, and the deterministic `SimulatedProbe`.

## 2. Electrical Safety Fence & Railroad Integrity

r[JF-SAFE-001@v1]
Before transitioning any device's instruction register to `EXTEST`, JTAGForge shall execute a `SAMPLE` or `PRELOAD` cycle loading each output-capable boundary cell's BSDL safe state (or captured live pin state when configured) so external nets experience zero unintended transient glitches.

r[JF-SAFE-002@v1]
JTAGForge shall enforce a mandatory `PinSafetyFence` compiled from BSDL cell attributes, board netlists (`PCBForge`, KiCad, Altium, IPC-D-356), and explicit `forbid_nets`/`forbid_pins` declarations; any attempt to assert output enable on a power/ground net, forbidden pin, or multi-driver conflicting net shall fail preflight validation with zero TCK edges emitted.

r[JF-RAIL-001@v1]
All JTAGForge command handlers, BSDL parsers, bus engines, and device drivers shall return zero-boxing `RailwayForge` `[Union]` `Result<T, JtagError>` values (compiling clean under `RailwayForge.Analyzers` `RF0001`–`RF0003`) and compose linear `Validate -> Authorize -> SafetyFence -> Plan -> Acquire -> Execute -> Reconcile` pipelines that short-circuit before hardware side effects.

r[JF-RAIL-002@v1]
When a timeout, USB disconnect, or cancellation occurs after a mutating hardware operation (such as an `EXTEST` pin drive or non-volatile flash erase/write), JTAGForge shall report an explicit `JtagError.OutcomeUnknown` carrying a `RecoveryReport`, attempt safe-state `TRST`/TLR release where reachable, and forbid automatic replay until reconciled.

## 3. Virtual Buses, External Chip Library & Acceleration

r[JF-BUS-001@v1]
JTAGForge shall provide typed virtual bus abstractions (`ISpiBus`, `II2cBus`, `IMdioBus`, `IParallelBus`, `INandBus`) backed by batched BSDL `EXTEST` bit-banging so any external non-JTAG chip wired to a JTAG-compliant FPGA or MCU can be controlled without target firmware or an FPGA bitstream.

r[JF-BUS-002@v1]
JTAGForge shall support transparent bus acceleration (`IBusAccelerator`) by loading a SHA-256 verified FPGA bridge bitstream (or `Cameo.Embed` target agent) behind the exact same `ISpiBus`/`INandBus`/`II2cBus` contracts so device tests and flash programmers switch from zero-bitstream copper bring-up to high-speed operation without modifying device driver code.

r[JF-DEV-001@v1]
JTAGForge shall ship a versioned, unit-tested external device library covering JEDEC SPI NOR (with `0x9F` Read ID and JESD216 SFDP), SPI NAND, parallel 8-bit/16-bit ONFI NAND, I2C bus discovery/EEPROM/sensors, IEEE 802.3 MDIO Ethernet PHYs, and asynchronous SRAM/DDR connectivity checks.

r[JF-DEV-002@v1]
The SPI NOR and SPI NAND copper-verification routines shall detect opens, shorts, and stuck-at faults on `CS#`, `SCK`, `MOSI`, and `MISO` via idle pull checks, JEDEC ID verification, and multi-byte SFDP/parameter-page reads without issuing destructive erase/program commands unless explicitly requested.

r[JF-DEV-003@v1]
The parallel ONFI NAND copper-verification routine shall verify `CE#`, `CLE`, `ALE`, `WE#`, `RE#`, `R/B#`, and `IO[7:0]` (and `IO[15:8]` for 16-bit parts) using non-destructive Reset (`0xFF`) `R/B#` timing checks, Read ID (`0x90`) / ONFI signature reads, and parameter-page CRC verification.

r[JF-DEV-004@v1]
The `copper.*` and `flash.*` commands shall run against external chips described in a board file's `devices` section on any supported probe, confirming the scan chain's device count and IDCODEs before driving a pin and resetting the chain afterwards. Parallel 8-bit ONFI NAND shall support raw read, block erase and page program with readback verification, taking geometry from a CRC-valid parameter page, refusing write-protected parts and marked bad blocks before changing the array, and reporting an interrupted or timed-out write as `OutcomeUnknown`.

r[JF-DEV-005@v1]
`copper.check_all` shall check every chip described in the board file using only operations that change neither stored data nor outputs (IDs, status registers, listed register reads, and setting and clearing a volatile write-enable latch), report pass, fail, inconclusive or not tested per chip, and never report a pass when a stuck line could give the same reading. While any chip is accessed, the chip selects of all other described chips shall be held inactive, and chips that cannot be read back shall never be accessed. SPI SRAM, FRAM, MRAM and EEPROM, I2C SRAM, FRAM and EEPROM, and asynchronous 8-bit and 16-bit parallel SRAM, FRAM and MRAM shall support read, verified write, and a pattern test that restores the original contents.

r[JF-DEV-006@v1]
SPI NAND page programming shall refuse a write-protected part unless the caller asks for it to be unlocked, refuse a block marked bad unless the caller turns that check off, report the part's own erase and program fail flags, and report a timed-out write as `OutcomeUnknown`. A refusal shall leave the part unchanged. Unlocking shall clear only the block-protect bits and be stated in the report.

## 4. Interconnect ATPG, Fault Diagnosis & Reverse Engineering

r[JF-ATPG-001@v1]
Given a board netlist and device BSDL files, JTAGForge shall automatically generate interconnect test vectors (Modified Counting Sequence, Walking-1/0, and True/Complement) covering all JTAG-to-JTAG nets and report pin-exact diagnoses for stuck-at-0, stuck-at-1, open-pin, and net-to-net bridge-short faults.

r[JF-ATPG-002@v1]
In zero-netlist mode, JTAGForge shall support interactive pin buzz/watch (`buzz`), automated netlist discovery (`discover-nets`) via safe walking-1 probing, and known-good board signature learning and comparison (`golden-capture` / `golden-diff`).

r[JF-ATPG-003@v1]
JTAGForge shall import and export IEEE/industry-standard SVF test vectors so generated interconnect and cluster tests can interoperate with external ATE and legacy programmers.

## 5. Cameo-JTAG Language & Multi-Language SDK

r[JF-LANG-001@v1]
JTAGForge shall embed `Cameo-script` 1.0 as `Cameo-JTAG`, exposing strongly typed `jtag.*` host APIs, a static type-checked prelude (`jtag.d.tl`), compile-time `Bv<N>` bitvectors, `SharpUnits` physical quantities (clock frequency, voltage, timeouts), and `@board`/`@safety`/`@test` declaration attributes.

r[JF-LANG-002@v1]
`Cameo-JTAG` test suites shall support a strictly deterministic `--hermetic` preflight mode that type-checks, lints, validates `PinSafetyFence` rules, and dry-runs against `JTAGForge.Simulation` with zero host filesystem/network/hardware side effects before physical execution.

r[JF-LANG-003@v1]
Scripts shall be able to check, open, read and (with `FlashWrite`) write the chips described in the board file. While a script uses any bus on that device, the chip selects of all other described chips shall be held inactive. On a real probe the scan chain shall be confirmed before a script with described chips drives any pin, and shall be reset when the script ends. The shipped `chips/` drivers shall refuse to change stored data without `FlashWrite`, except `at24_eeprom`, which demonstrates raw I2C transfers.

r[JF-SDK-001@v1]
Every capability exposed to `Cameo-JTAG` (chain discovery, BSDL control, virtual buses, external chip library, ATPG, and simulation) shall be identically callable from C# 15 via `JTAGForge.Sdk` and via stable JSON CLI / MCP commands so users can author tests in Cameo-JTAG, C#, or any external language.

## 6. Virtual Board Simulation, Waveforms & Observability

r[JF-SIM-001@v1]
`JTAGForge.Simulation` shall execute real BSDL scan vectors against virtual boards containing behavioral SPI NOR, SPI NAND, ONFI NAND, and I2C chip models, and support deterministic fault injection (`open`, `short`, `stuck0`, `stuck1`, `resistive`) to measure and verify test-suite fault coverage in CI.

r[JF-OBS-001@v1]
JTAGForge shall instrument all command stages, TAP batches, and device transactions using `LogForge.StaticLogger` with zero allocations when disabled, attaching `SharpUnits` telemetry (TCK frequency, shift latency, bus clock rate) and automatic backtrace ring dumps on failure.

r[JF-OBS-002@v1]
JTAGForge shall export captured or simulated boundary-scan pin and virtual-bus waveforms to `.fst` via `Cameo.Fst` and expose an explicit typed command to open waveforms in Surfer while keeping headless export independent of any desktop GUI process.

## 7. Shared Command Bus, CLI, MCP, GUI & Traceability

r[JF-CMD-001@v1]
Every user-visible operation in JTAGForge shall be registered once in a shared typed `JtagCommandRegistry` and reused identically across `jtagforge` CLI, JSON mode, `jtagforge mcp`, `JTAGForge.Tui`, and `JTAGForge.Gui` with machine-readable output strictly separated from diagnostic logs.

r[JF-MCP-001@v1]
The `jtagforge mcp` server shall pin its hardware probe (or simulated board) at server startup, reject arbitrary endpoints or raw unvalidated executable uploads, default to read-only inspection/simulation, require explicit startup opt-in for `EXTEST` driving and flash writes, serialize per-probe access, and separate revisioned test-plan authoring from execution.

r[JF-DOC-001@v1]
JTAGForge shall emit `ReqForge`-compatible JUnit/TRX, Cobertura coverage, and structured test-run evidence for every simulated or hardware test run, and maintain a `DocForge` publication pipeline generating the HTML handbook, Roslyn C# & Cameo-JTAG API references, live `T0`–`T4` closure matrix, and `llms.txt` agent index.
