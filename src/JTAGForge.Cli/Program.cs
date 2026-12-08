using System.Text.Json;
using JTAGForge;
using JTAGForge.Cli;
using JTAGForge.Commands;

// jtagforge info | preflight <script> | bsdl parse <file> | chain scan | pin sample [--tap N]  (add --json for raw JSON)
// jtagforge mcp [--simulate] [--enable-extest] [--enable-flash-write]
// Machine-readable output goes to stdout; diagnostics go to stderr.
string[] cliArgs = args;
if (cliArgs.Length == 0 || cliArgs[0] is "-h" or "--help")
{
    Console.Error.WriteLine("usage: jtagforge info | preflight <script.cameo> | bsdl parse <file.bsd> | chain scan | pin sample [--tap N] [--json]");
    Console.Error.WriteLine("       jtagforge mcp [--simulate] [--enable-extest] [--enable-flash-write]");
    return cliArgs.Length == 0 ? 2 : 0;
}

bool json = cliArgs.Contains("--json");
JtagHostContext host = JtagHostContext.ReadOnlySimulated;
if (cliArgs.Contains("--enable-extest"))
    host = host.WithGranted(JtagCapabilities.ExtestDrive);
if (cliArgs.Contains("--enable-flash-write"))
    host = host.WithGranted(JtagCapabilities.FlashWrite);

string[] positional = cliArgs.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
int tap = 0;
int tapFlag = Array.IndexOf(cliArgs, "--tap");
if (tapFlag >= 0)
{
    if (tapFlag + 1 >= cliArgs.Length || !int.TryParse(cliArgs[tapFlag + 1], out tap))
    {
        Console.Error.WriteLine("--tap requires an integer.");
        return 2;
    }

    positional = positional.Where(p => p != cliArgs[tapFlag + 1]).ToArray();
}

switch (positional[0])
{
    case "info":
        return Print(await new JtagCommandRegistry(host).InvokeAsync("system.info", new Dictionary<string, string>()), json);

    case "preflight":
    {
        if (positional.Length < 2 || !File.Exists(positional[1]))
        {
            Console.Error.WriteLine("preflight requires an existing script path.");
            return 2;
        }

        return Print(await new JtagCommandRegistry(host).InvokeAsync("cameo.preflight", new Dictionary<string, string>
        {
            ["source"] = File.ReadAllText(positional[1]),
            ["fileName"] = Path.GetFileName(positional[1]),
        }), json);
    }

    case "bsdl" when positional.Length >= 3 && positional[1] == "parse":
    {
        // The operator named this file explicitly, so its directory is the workspace for this one call.
        string full = Path.GetFullPath(positional[2]);
        var cliHost = host with { WorkspaceRoot = Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory() };
        return Print(await new JtagCommandRegistry(cliHost).InvokeAsync("bsdl.parse", new Dictionary<string, string> { ["path"] = full }), json);
    }

    case "chain" when positional.Length >= 2 && positional[1] == "scan":
        return Print(await new JtagCommandRegistry(host).InvokeAsync("chain.scan", new Dictionary<string, string>()), json);

    case "pin" when positional.Length >= 2 && positional[1] == "sample":
        return Print(await new JtagCommandRegistry(host).InvokeAsync("pin.sample",
            new Dictionary<string, string> { ["tap"] = tap.ToString(System.Globalization.CultureInfo.InvariantCulture) }), json);

    case "mcp":
        return await McpServer.RunAsync(new JtagCommandRegistry(host), Console.In, Console.Out, Console.Error);

    default:
        Console.Error.WriteLine($"unknown command '{string.Join(' ', positional)}'.");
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
