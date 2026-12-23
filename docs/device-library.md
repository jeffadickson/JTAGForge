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
| `SpiNandProgrammer` | `ISpiBus` | `0x13`/`0x03` page read plus `FlashWrite`-gated `0xD8` block erase, `0x02` load, `0x10` execute, `0x0F 0xC0` OIP polling, and readback verify. |
| `OnfiNand8Programmer` | `INand8Bus` | `0x00`/`0x30` raw page read plus `FlashWrite`-gated `0x60`/`0xD0` block erase and `0x80`/`0x10` page program, with parameter-page geometry, bad-block and `WP#` checks, `0x70` status and readback verify. |

## Pluggable Cameo-JTAG `chips/` modules

Pure `.cameo` chip drivers (no C# rebuild required):
- `chips/adc12s101.cameo`: TI `ADC12S101` 12-bit 3-wire SPI Mode 3 SAR ADC (with 4-bit leading-zero framing check and voltage conversion).
- `chips/at24_eeprom.cameo`: I2C `AT24Cxx` EEPROM probe, read, and write/verify.
- `chips/spi_nor_flash.cameo`: JEDEC SPI NOR copper check, read, and `FlashWrite`-gated programming wrapper.

## Virtual PCB verification (simulated evidence)

`JTAGForge.Simulation` provides `VirtualPcbBoard`, a simulated FPGA wired to virtual
SPI NOR, SPI NAND, 8-bit ONFI NAND, and I2C devices with fault injection (`open:`,
`stuck0:`, `stuck1:`, `short:`). All current copper-verification results are
**simulated virtual-PCB evidence**, not physical Tang Primer 20K Dock bench results.

Planned for later phases: MDIO PHYs, SRAM/DDR connectivity checks, and physical bench
verification on the Tang Primer 20K Dock.
