# Cameo-JTAG Language Guide

Cameo-JTAG is `Cameo-script` plus a `jtag` host module. Scripts run in the hermetic
profile: no file, network or hardware access.

Phase 0 exposes:

| Function | Purpose |
|---|---|
| `jtag.version()` | JTAGForge version string |
| `jtag.is_pin_allowed(pin)` | Whether the safety policy allows driving `pin` |

```cameo
let ok = jtag.is_pin_allowed("L14")
```
