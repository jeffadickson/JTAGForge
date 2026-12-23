using System.Text.Json;
using System.Text.Json.Nodes;
using JTAGForge.Commands;

namespace JTAGForge.Cli;

/// <summary>
/// Minimal MCP (JSON-RPC 2.0, newline-delimited over stdio) adapter over the shared command registry.
/// Machine-readable responses go to the output writer only; diagnostics go to the error writer.
/// <satisfies id="JF-MCP-001"/>
/// <satisfies id="JF-CMD-001"/>
/// </summary>
internal static class McpServer
{
    private static readonly string[] ExposedTools =
    [
        "system.info",
        "cameo.preflight",
        "cameo.run",
        "pin.check_safety",
        "bsdl.parse",
        "chain.scan",
        "pin.sample",
        "netlist.safety_check",
        "copper.verify_spi_nor",
        "copper.verify_spi_nand",
        "copper.verify_onfi_nand",
        "copper.scan_i2c",
        "copper.check_all",
        "memory.read",
        "memory.write",
        "memory.test",
        "atpg.run",
        "atpg.discover_nets",
        "atpg.buzz",
        "atpg.golden_capture",
        "atpg.golden_diff",
        "svf.parse",
        "flash.program_nor",
        "flash.program_nand",
        "flash.read_onfi_nand",
        "flash.erase_onfi_nand",
        "flash.program_onfi_nand",
        "probe.scan",
    ];

    public static async Task<int> RunAsync(JtagCommandRegistry registry, TextReader input, TextWriter output, TextWriter error)
    {
        await error.WriteLineAsync($"jtagforge mcp: probe={registry.Host.ProbeEndpoint} capabilities={registry.Host.GrantedCapabilities}");
        string? line;
        while ((line = await input.ReadLineAsync()) is not null)
        {
            line = line.TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(line))
                continue;

            JsonNode? response;
            try
            {
                response = await HandleAsync(registry, JsonNode.Parse(line));
            }
            catch (JsonException ex)
            {
                response = Error(null, -32700, "Parse error: " + ex.Message);
            }

            if (response is not null)
                await output.WriteLineAsync(response.ToJsonString());
        }

        return 0;
    }

    private static async Task<JsonNode?> HandleAsync(JtagCommandRegistry registry, JsonNode? request)
    {
        if (request is not JsonObject obj)
            return Error(null, -32600, "Invalid request.");

        JsonNode? id = obj["id"]?.DeepClone();
        string? method = obj["method"]?.GetValue<string>();
        if (method is null)
            return Error(id, -32600, "Missing method.");

        // Notifications carry no id and receive no response.
        if (id is null)
            return null;

        switch (method)
        {
            case "initialize":
                return Ok(id, new JsonObject
                {
                    ["protocolVersion"] = "2024-11-05",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "jtagforge", ["version"] = "0.1.0" },
                });
            case "ping":
                return Ok(id, new JsonObject());
            case "tools/list":
                return Ok(id, new JsonObject { ["tools"] = ToolList(registry) });
            case "tools/call":
                return await CallAsync(registry, id, obj["params"] as JsonObject);
            default:
                return Error(id, -32601, $"Method not found: {method}");
        }
    }

    private static JsonArray ToolList(JtagCommandRegistry registry)
    {
        var tools = new JsonArray();
        foreach (JtagCommandDescriptor d in registry.Descriptors.Where(d => ExposedTools.Contains(d.Id)))
        {
            tools.Add(new JsonObject
            {
                ["name"] = d.Id,
                ["description"] = d.Description,
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = new JsonObject { ["type"] = "string" },
                },
            });
        }

        return tools;
    }

    private static async Task<JsonNode> CallAsync(JtagCommandRegistry registry, JsonNode id, JsonObject? p)
    {
        string? name = p?["name"]?.GetValue<string>();
        if (name is null || !ExposedTools.Contains(name))
            return Error(id, -32602, $"Unknown or unavailable tool '{name}'.");

        var args = new Dictionary<string, string>();
        if (p?["arguments"] is JsonObject a)
        {
            foreach (var kv in a)
                args[kv.Key] = kv.Value?.ToString() ?? "";
        }

        var result = await registry.InvokeAsync(name, args);
        bool ok = result.TryGetValue(out string? payload, out JtagError? failure);
        string text = ok ? payload! : JsonSerializer.Serialize(new { code = failure!.Code, message = failure.Message });
        return Ok(id, new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = !ok,
        });
    }

    private static JsonNode Ok(JsonNode id, JsonNode result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonNode Error(JsonNode? id, int code, string message) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        };
}
