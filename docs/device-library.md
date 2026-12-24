# External Chip Library

Every external-chip verifier is written once against typed bus interfaces in
`JTAGForge.Buses` (`ISpiBus`, `INand8Bus`, `II2cBus`, with `IBusAccelerator` reserved
for future FPGA bridges). The BSDL bit-banging implementations (`BsdlSpiBus`,
`BsdlNand8Bus`, `BsdlI2cBus`) enforce the `PinSafetyPolicy` before driving any pin,
batch each transfer into a single `IBatchedJtagTransport` submission, and optionally
record pin levels to `.fst` waveforms via `BsrWaveformRecorder` (`Cameo.Fst`).

## Implemented verifiers (Phase 3)

| Verifier | Bus | Non-destructive copper checks |
|---|---|---|
| `JedecSpiNorVerifier` | `ISpiBus` | Idle MISO pull-up check, JEDEC ID (`0x9F`), Status Register 1 (`0x05`), JESD216 `"SFDP"` header (`0x5A`). |
| `SpiNandVerifier` | `ISpiBus` | Reset (`0xFF`), JEDEC ID (`0x9F 0x00`), status/feature register (`0x0F 0xC0`). |
| `OnfiNand8Verifier` | `INand8Bus` | Reset (`0xFF`) + `R/B#` observation, `"ONFI"` signature (`0x90 @ 0x20`), ID (`0x90 @ 0x00`), status (`0x70`), 256-byte Parameter Page (`0xEC`) with ONFI CRC-16 (poly `0x8005`, init `0x4F4E`). |
| `I2cBusScanner` | `II2cBus` | Idle `SCL`/`SDA` pull-up check followed by 7-bit address scan and expected-address verification. |
| `SpiNorProgrammer` | `ISpiBus` | `0x03` read plus `FlashWrite`-gated `0x06` WREN, `0x20` 4 KiB sector erase, `0x02` 256B page program, `0x05` WIP polling, and readback verify. |
| `SpiNandProgrammer` | `ISpiBus` | `0x13`/`0x03` page read plus `FlashWrite`-gated `0xD8` block erase, `0x02` load, `0x10` execute, `0x0F 0xC0` busy and fail flags, and readback verify. Refuses protected parts (unless asked to unlock) and blocks marked bad. Assumes 2048-byte pages and 64 pages per block. |
| `OnfiNand8Programmer` | `INand8Bus` | `0x00`/`0x30` raw page read plus `FlashWrite`-gated `0x60`/`0xD0` block erase and `0x80`/`0x10` page program, with parameter-page geometry, bad-block and `WP#` checks, `0x70` status and readback verify. |
| `ChipIntegrityVerifier` | `ISpiBus`, `II2cBus`, `IParallelBus` | Read-only first-pass check for every other chip kind (table below). |
| `SpiMemory`, `I2cMemory`, `ParallelMemory` | `ISpiBus`, `II2cBus`, `IParallelBus` | SRAM, FRAM, MRAM and EEPROM read, plus `FlashWrite`-gated verified write and a pattern test that restores the contents. The parallel test also proves every address line. |

## Read-only checks by chip kind

`copper.check_all` runs the verifiers above and one of these for each entry in the board file's `chips` list:

| `kind` | What is done | Notes |
|---|---|---|
| `spiSram` | Read the mode register (`0x05`) | Expects a sequential or page mode value. Byte mode reads `00`, which is inconclusive; run `memory test`. |
| `spiPsram` | Read ID (`0x9F`) | ID only. PSRAM cannot refresh while selected and boundary scan is slow, so its data cannot be accessed and may be lost during the check. |
| `spiFram`, `spiMram`, `spiEeprom` | Set and clear the write-enable latch (`0x06`, `0x04`), reading status (`0x05`) each time | No data is written. FRAM can also check `expectedId`. |
| `spi` | The register reads you list in `checks` | List only commands that read. The tool cannot tell a read command from a write. |
| `i2c` | Acknowledge, then the reads you list | At most one byte, a register address, may be sent. |
| `i2cSram`, `i2cFram`, `i2cEeprom` | As `i2c` | Set `sizeBytes` to read, write or test. Up to 64 KiB. |
| `parallelSram`, `parallelFram`, `parallelMram` | Walk ones and zeros over all lines with the chip deselected, then read addresses that differ in one line | 8 or 16 bits. Contents too uniform to prove every line, such as blank memory, are inconclusive. Write enable is only proven by `memory test`. Not for PSRAM. |
| `keepDeselected` | Nothing | For write-only chips such as many DACs. Reported as not tested. |

Results are `Pass`, `Fail`, `Inconclusive` (a stuck line would read the same) or `NotTested`. The simulated bench has an
SRAM, a FRAM, an ADC, an I2C EEPROM, an 8-bit parallel memory and a DAC; PSRAM, SPI EEPROM, 16-bit and larger I2C memories are tested against scripted buses only.

## Pluggable Cameo-JTAG `chips/` modules

Pure `.cameo` chip drivers (no C# rebuild required):
see the driver table in the [Cameo-JTAG guide](cameo-jtag-guide.md).

## Virtual PCB verification (simulated evidence)

`JTAGForge.Simulation` provides `VirtualPcbBoard`, a simulated FPGA wired to virtual
SPI NOR, SPI NAND, SPI SRAM, SPI FRAM, 8-bit ONFI NAND, ADC, DAC, and I2C devices with fault injection (`open:`,
`stuck0:`, `stuck1:`, `short:`). All current copper-verification results are
**simulated virtual-PCB evidence**, not physical Tang Primer 20K Dock bench results.

Planned for later phases: MDIO PHYs, parallel NOR flash, DDR connectivity checks, and physical bench
verification on the Tang Primer 20K Dock.
