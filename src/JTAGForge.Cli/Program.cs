using System.Text.Json;
using JTAGForge;
using JTAGForge.Cli;
using JTAGForge.Commands;

// jtagforge info [--json] | preflight <script> [--json] | mcp [--simulate] [--enable-extest] [--enable-flash-write]
// Machine-readable output goes to stdout; diagnostics go to stderr.
string[] cliArgs = args;
if (cliArgs.Length == 0 || cliArgs[0] is "-h" or "--help")
{
    Console.Error.WriteLine("usage: jtagforge info [--json] | preflight <script.cameo> [--json] | mcp [--simulate] [--enable-extest] [--enable-flash-write]");
    return cliArgs.Length == 0 ? 2 : 0;
}

bool json = cliArgs.Contains("--json");
JtagHostContext host = JtagHostContext.ReadOnlySimulated;
if (cliArgs.Contains("--enable-extest"))
    host = host.WithGranted(JtagCapabilities.ExtestDrive);
if (cliArgs.Contains("--enable-flash-write"))
    host = host.WithGranted(JtagCapabilities.FlashWrite);
var registry = new JtagCommandRegistry(host);

switch (cliArgs[0])
{
    case "info":
    {
        var result = registry.Invoke("system.info", new Dictionary<string, string>());
        return Print(result, json);
    }

    case "preflight":
    {
        if (cliArgs.Length < 2 || !File.Exists(cliArgs[1]))
        {
            Console.Error.WriteLine("preflight requires an existing script path.");
            return 2;
        }

        var result = registry.Invoke("cameo.preflight", new Dictionary<string, string>
        {
            ["source"] = File.ReadAllText(cliArgs[1]),
            ["fileName"] = Path.GetFileName(cliArgs[1]),
        });
        return Print(result, json);
    }

    case "mcp":
        return await McpServer.RunAsync(registry, Console.In, Console.Out, Console.Error);

    default:
        Console.Error.WriteLine($"unknown command '{cliArgs[0]}'.");
        return 2;
}

static int Print(RailwayForge.Result<string, JtagError> result, bool json)
{
    if (result.TryGetValue(out string? payload, out JtagError? error))
    {
        Console.Out.WriteLine(json ? payload : JsonSerializer.Serialize(JsonDocument.Parse(payload).RootElement, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    Console.Error.WriteLine($"{error.Code}: {error.Message}");
    if (json)
        Console.Out.WriteLine(JsonSerializer.Serialize(new { code = error.Code, message = error.Message }));
    return 1;
}
