# Architecture & Safety Fence

Thin surfaces (CLI, MCP, TUI, GUI, SDK) call one shared typed command registry
(`JtagCommandRegistry`). Every command runs a short-circuiting railroad:
`Validate -> Authorize -> SafetyFence -> Execute`, returning `Result<T, JtagError>`.

```mermaid
flowchart LR
    CLI --> Registry
    MCP --> Registry
    SDK --> Registry
    Registry --> Safety[PinSafetyPolicy]
    Registry --> Bsdl[BSDL model + validator]
    Registry --> Cameo[Cameo-JTAG hermetic engine]
```

## Pin safety fence

Pins and nets listed as forbidden (power, ground, configuration, flight-prohibited pins)
can never be driven. A drive request against them fails with `JtagError.SafetyViolation`
before any TCK edge would be emitted.

## Capabilities

The host starts read-only. `ExtestDrive`, `FlashWrite` and `FpgaBridge` must be granted
explicitly at startup; callers cannot escalate at run time.
