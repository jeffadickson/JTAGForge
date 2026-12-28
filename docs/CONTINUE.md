# How to pick up this work

Read this first when you continue JTAGForge without the earlier conversation. It says what is true now; the history is in
Git. Every commit updates it. Rewrite what has changed instead of adding a diary.

Last updated: 2026-12-28, with the boot flash in the Tang Primer 20K Dock board file.

## Prompt to start with

> Read `docs/CONTINUE.md` and `AGENTS.md` in JTAGForge first. Then continue with "Next step". Do not drive any pin of the
> real board until I have agreed to it.

## Goal

A program that controls an FPGA through its BSDL file, checks the copper to the chips around it (NAND, NOR, RAM, I2C and
others), and programs those chips. First-pass checks must be harmless: read IDs and status registers, and never change an
output such as a DAC voltage.

## Where it stands

| Part | State |
|---|---|
| Copper checks, read, erase and program for SPI NOR, SPI NAND and ONFI NAND | Works on simulated chips |
| Serial and parallel RAM, FRAM, MRAM, EEPROM | Works on simulated chips |
| Cameo drivers for every chip (`chips/`), with C++ and Python examples (`examples/`) | Works on simulated chips |
| Real board: Tang Primer 20K on the Dock | Only the IDCODE was read, `0x0000081B`, as expected. No pin was driven |
| Boot flash in `boards/tang-primer-20k-dock.json` | Written and tested against the simulation, **not checked on the real board** |

The 338 unit tests are simulated evidence. The IDCODE read is the only bench result.

The work is on the branch `real-board-and-onfi-nand`. Pull request 1 from it is already merged into `main`, so later
commits on the branch need a new pull request.

## Next step: check the boot flash on the real board

This is blocked on one file, the official Gowin BSDL for the GW2A-18 in the 256-pin package. It is not in the Gowin EDA
install.

1. The owner of the board logs in at <https://www.gowinsemi.com/en/support/database/1281/> and downloads the archive
   named **BSDL** (7Z, not "GW1NS-4C BSDL"). It is not confirmed that this archive covers the part.
2. Extract it into a new, empty folder outside the repository. Do not commit Gowin's file.
3. Find the file for the GW2A-18 PBGA256/PG256. Check that its IDCODE matches `0x0000081B` (the top four bits, the
   revision, may differ):

   ```powershell
   dotnet src/JTAGForge.Cli/bin/Release/net11.0/jtagforge.dll bsdl parse C:\path\to\GW2A.bsd
   ```

4. Make libusb available. `probe scan` and `chain scan` fail with "Unable to load DLL 'libusb-1.0'" without it. On the
   development PC, run this once in each terminal; setting `FPGALOADER_LIBUSB_PATH` alone does not work:

   ```powershell
   $env:PATH = "J:\dev\tools\msys64\ucrt64\bin;$env:PATH"
   ```

5. Read the ID again. This drives no pins:

   ```powershell
   dotnet src/JTAGForge.Cli/bin/Release/net11.0/jtagforge.dll chain scan --probe ftdi://ft2232/A --bsdl C:\path\to\GW2A.bsd
   ```

6. **Ask the owner first**, because EXTEST takes the pins away from the design running in the FPGA. Then run the check. It
   only reads from the flash:

   ```powershell
   dotnet src/JTAGForge.Cli/bin/Release/net11.0/jtagforge.dll copper all --probe ftdi://ft2232/A --bsdl C:\path\to\GW2A.bsd --board-file boards/tang-primer-20k-dock.json --enable-extest
   ```

7. If the ID is read, add it to the board file as `expectedId`, and record the bench result here and in
   `docs/cli-and-mcp.md`.

If no flash answers, do not conclude that the wiring is bad. An earlier probe with FPGALoader through its Gowin JTAG bridge
did not find the flash either. That is a different path, and the cause is not known. On Dock boards before V3714, DIP
switch 1 must be on to enable the core board; this board already answers over JTAG.

## About the Tang board file

- Flash pins: select `M9`, clock `L10`, data to the flash `R10`, data from the flash `P10`. Gowin's package data and the
  LiteX board definition agree. Sipeed states 32 Mbit but no part number.
- `forbiddenPins` locks the clock, DDR3, JTAG, configuration pins, and pins driven by other parts.
- Not described: DDR3, Ethernet PHY, SD card, audio DAC and HDMI. JTAGForge has no check for them.

## Open question

NAND programming refuses a bad block; it does not skip to the next good one. A skip-bad-blocks mode was offered and not
answered. Do not build it unasked.

## Build and check

Clone with `--recursive`. `external/Cameo-script` is a private repository, so the clone needs access to it.

```powershell
dotnet build JTAGForge.slnx -c Release
```

To save time, run the tests as three groups at once. Together they are all 338 tests:

```powershell
dotnet test tests/JTAGForge.UnitTests -c Release --no-build --filter "FullyQualifiedName~Phase9|FullyQualifiedName~Phase10"
```

```powershell
dotnet test tests/JTAGForge.UnitTests -c Release --no-build --filter "FullyQualifiedName~Phase8"
```

```powershell
dotnet test tests/JTAGForge.UnitTests -c Release --no-build --filter "FullyQualifiedName!~Phase8&FullyQualifiedName!~Phase9&FullyQualifiedName!~Phase10"
```

The Cameo embedding tests need a C++ compiler (g++ or clang++).

## Rules that are easy to break

- Never use the `*_bench.bsd` files, or an invented BSDL, on a real board. They are simulation models and could drive the
  wrong pins.
- CI is switched off on purpose. Leave it off unless the owner asks. It reads the private submodule with the secret
  `CAMEO_SCRIPT_READ_TOKEN`.
- Never copy or link GPL code. See `AGENTS.md` for the other rules on commands, errors and requirements.
- Commit and push only when the owner asks. This repository is public: use the GitHub noreply address for commits.
