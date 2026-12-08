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

Phase 0: contracts, safety fence, BSDL model validation, Cameo-JTAG hermetic preflight,
shared command registry, CLI and a read-only-by-default MCP server skeleton.
See [Architecture](architecture.md) and [Requirements](requirements.md).
