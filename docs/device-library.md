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

## Virtual PCB verification (simulated evidence)

`JTAGForge.Simulation` provides `VirtualPcbBoard`, a simulated FPGA wired to virtual
SPI NOR, SPI NAND, 8-bit ONFI NAND, and I2C devices with fault injection (`open:`,
`stuck0:`, `stuck1:`, `short:`). All current copper-verification results are
**simulated virtual-PCB evidence**, not physical Tang Primer 20K Dock bench results.

Planned for later phases: MDIO PHYs, SRAM/DDR connectivity checks, and physical bench
verification on the Tang Primer 20K Dock.
