# JTAGForge

Open-source, clean-room (MIT) boundary-scan and external-chip test suite on **.NET 11 / C# 15**.
Drive FPGA/MCU pins through BSDL `EXTEST`, verify copper to SPI NOR/NAND and ONFI NAND,
and script it in **Cameo-JTAG**, C#, CLI or MCP.

## Clone

```powershell
git clone --recursive https://github.com/jeffadickson/JTAGForge.git
```

Submodules: `external/FPGALoader` (brings `RailwayForge` and `LogForge`) and
`external/Cameo-script` (brings `SharpUnits`, `SharpSafeNumerics`).

## Build and run

```powershell
dotnet build JTAGForge.slnx -c Release
dotnet test JTAGForge.slnx -c Release --no-build
dotnet run --project src/JTAGForge.Cli -c Release -- info --json
```

To continue the development work, start with [docs/CONTINUE.md](docs/CONTINUE.md).

## Design highlights

- Typed railroad commands (`Result<T, JtagError>`), shared by CLI, MCP and SDK.
- Mandatory pin safety fence; read-only-by-default MCP with a startup-pinned probe.
- Hermetic Cameo-JTAG preflight.
- ReqForge requirements in [docs/requirements.md](docs/requirements.md); DocForge site config in `docforge.json`.
- Bench target: Tang Primer 20K Dock (hardware regression, later phase).

## Licensing

MIT. JTAGForge is clean-room and contains no code from GPL-licensed boundary-scan tools.
