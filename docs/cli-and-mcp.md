# CLI & MCP Reference

```text
jtagforge info [--json]
jtagforge preflight <script.cameo> [--json]
jtagforge mcp [--simulate] [--enable-extest] [--enable-flash-write]
```

`jtagforge mcp` speaks JSON-RPC 2.0 over stdio. Machine-readable output goes to stdout
only; diagnostics go to stderr. The probe endpoint is fixed at startup, and the server is
read-only unless `--enable-extest` or `--enable-flash-write` is passed.

Tools: `system.info`, `cameo.preflight`, `pin.check_safety`.
