# JTAGForge development instructions

Read `docs/CONTINUE.md` first: it says where the work stands and what is next. Update it in every commit.

## Licensing

- JTAGForge is clean-room MIT. Never copy or link code from GPL projects (for example OpenTraceJTAG).
- Parse BSDL and netlists from the IEEE 1149.1/1149.6 specifications and public formats.

## Requirements and docs

- Requirements live in `docs/requirements.md` as `r[JF-...@vN]`. Preserve stable IDs.
- Trace code with `/// <satisfies id="JF-..."/>` and tests with `/// <verifies id="JF-..."/>`.
- Docs are built with DocForge (`docforge.json`).

## Typed commands and railroad policy

- Every user-visible operation is a typed command registered once in `JtagCommandRegistry` and reused by CLI, JSON, MCP, TUI and GUI. Adapters stay thin.
- Return `Result<T, JtagError>` for expected outcomes. Compose Validate, Authorize, SafetyFence, Execute so failures short-circuit before side effects.
- A timeout after a hardware write is `JtagError.OutcomeUnknown` with a `RecoveryReport`. Never auto-replay.
- Use LogForge for diagnostics; keep machine-readable output on stdout.

## Safety

- Never drive pins forbidden by `PinSafetyPolicy`. Load safe state (SAMPLE/PRELOAD) before EXTEST.
- MCP: read-only by default; endpoint fixed at startup; no arbitrary endpoints, raw writes or uploaded code.
- Distinguish simulated evidence from bench results. Bench target: Tang Primer 20K Dock.

## Build

`dotnet build JTAGForge.slnx -c Release` and `dotnet test JTAGForge.slnx -c Release`.
