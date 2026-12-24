using System.Text.Json;
using JTAGForge;
using JTAGForge.CameoJtag;
using JTAGForge.Cli;
using JTAGForge.Commands;

// jtagforge info | preflight <script.cameo> [--simulate] [--inject-fault <spec>] [--fst <file>] [--json]
// jtagforge run <script.cameo> [--board copper-bench] [--enable-extest] [--inject-fault <spec>] [--fst <file>] [--json]
// jtagforge cameo prelude
// jtagforge bsdl parse <file> | chain scan | pin sample [--tap N]
// jtagforge netlist safety <format> <file> <refdes> [--json]
// jtagforge copper all [--chip <name>] | memory read|write|test --chip <name>
// jtagforge copper spi-nor|spi-nand|onfi-nand|i2c-scan [--enable-extest] [--inject-fault <spec>] [--fst <file>] [--json]
// jtagforge mcp [--board copper-bench] [--simulate] [--enable-extest] [--enable-flash-write]
// Machine-readable output goes to stdout; diagnostics go to stderr.
string[] cliArgs = args;
if (cliArgs.Length == 0 || cliArgs[0] is "-h" or "--help")
{
    Console.Error.WriteLine("usage: jtagforge info | probe scan | bsdl parse <file.bsd> | chain scan | pin sample [--tap N] [--json]");
    Console.Error.WriteLine("       jtagforge preflight <script.cameo> [--simulate] [--inject-fault <spec>] [--fst <file>] [--json]");
    Console.Error.WriteLine("       jtagforge run <script.cameo> [--probe <uri>] [--bsdl <file.bsd>] [--board-file <file.json>] [--clock-hz <hz>] [--board copper-bench|tang-primer-20k-dock] [--enable-extest] [--enable-flash-write] [--json]");
    Console.Error.WriteLine("       jtagforge cameo prelude");
    Console.Error.WriteLine("       jtagforge netlist safety <pcbforge|ipc356|kicad> <file> <refdes> [--json]");
    Console.Error.WriteLine("       jtagforge copper spi-nor|spi-nand|onfi-nand|i2c-scan [--enable-extest] [--inject-fault <spec>] [--fst <file>] [--json]");
    Console.Error.WriteLine("       jtagforge copper all [--chip <name>] [--enable-extest] [--inject-fault <spec>] [--json]   (reads only; exit code 1 if any chip fails)");
    Console.Error.WriteLine("       jtagforge memory read --chip <name> [--address <a>] --length <n> [--enable-extest] [--json]");
    Console.Error.WriteLine("       jtagforge memory write --chip <name> --address <a> --hex <bytes>|--file <image.bin> [--enable-extest --enable-flash-write] [--json]");
    Console.Error.WriteLine("       jtagforge memory test --chip <name> [--address <a>] [--length <n>] [--enable-extest --enable-flash-write] [--json]");
    Console.Error.WriteLine("       jtagforge flash program-nor --address <addr> --hex <bytes> [--no-erase] [--enable-extest --enable-flash-write] [--json]");
    Console.Error.WriteLine("       jtagforge flash program-nand --page <p> [--column <c>] --hex <bytes> [--no-erase] [--unlock] [--ignore-bad-blocks] [--enable-extest --enable-flash-write] [--json]");
    Console.Error.WriteLine("       jtagforge flash read-onfi --page <p> --length <n> [--column <c>] [--include-spare] [--out <file.bin>] [--enable-extest] [--json]");
    Console.Error.WriteLine("       jtagforge flash erase-onfi --block <b> [--count <n>] [--ignore-bad-blocks] [--enable-extest --enable-flash-write] [--json]");
    Console.Error.WriteLine("       jtagforge flash program-onfi --page <p> [--column <c>] --hex <bytes>|--file <image.bin> [--include-spare] [--no-erase] [--ignore-bad-blocks] [--enable-extest --enable-flash-write] [--json]");
    Console.Error.WriteLine("       (copper, memory and flash use a real board with --probe <uri> --bsdl <file.bsd> --board-file <file.json>)");
    Console.Error.WriteLine("       jtagforge atpg run|discover-nets|buzz|golden-capture|golden-diff [--algorithm <alg>] [--tap N] [--cycles N] [--svf-out <file>] [--include-connectivity] [--enable-extest] [--inject-fault <spec>] [--json]");
    Console.Error.WriteLine("       jtagforge svf parse <file.svf> [--json]");
    Console.Error.WriteLine("       jtagforge mcp [--probe <uri>] [--bsdl <file.bsd>] [--board-file <file.json>] [--board copper-bench|interconnect-bench|tang-primer-20k-dock] [--simulate] [--enable-extest] [--enable-flash-write]");
    return cliArgs.Length == 0 ? 2 : 0;
}

bool json = false;
bool simulate = false;
bool includeConnectivity = false;
bool noErase = false;
JtagCapabilities granted = JtagCapabilities.ReadOnly;
int tap = 0;
int cycles = 4;
string? board = null;
string? probeUri = null;
string? bsdlFile = null;
string? boardFile = null;
uint? clockHz = null;
string? injectFault = null;
string? fstFile = null;
string? algorithm = null;
string? svfOutFile = null;
string? flashAddress = null;
string? flashPage = null;
string? flashColumn = null;
string? flashHex = null;
string? flashLength = null;
string? flashBlock = null;
string? flashCount = null;
string? flashFile = null;
string? flashOut = null;
string? chipName = null;
bool includeSpare = false;
bool ignoreBadBlocks = false;
bool unlock = false;
var positional = new List<string>();

for (int i = 0; i < cliArgs.Length; i++)
{
    string arg = cliArgs[i];
    switch (arg)
    {
        case "--json":
            json = true;
            break;
        case "--simulate":
            simulate = true;
            break;
        case "--enable-extest":
            granted |= JtagCapabilities.ExtestDrive;
            break;
        case "--enable-flash-write":
            granted |= JtagCapabilities.FlashWrite;
            break;
        case "--tap":
            if (i + 1 >= cliArgs.Length || !int.TryParse(cliArgs[++i], out tap))
            {
                Console.Error.WriteLine("--tap requires an integer.");
                return 2;
            }

            break;
        case "--board":
            if (i + 1 >= cliArgs.Length)
            {
                Console.Error.WriteLine("--board requires a value (e.g., copper-bench).");
                return 2;
            }

            board = cliArgs[++i];
            break;
        case "--inject-fault":
            if (i + 1 >= cliArgs.Length)
            {
                Console.Error.WriteLine("--inject-fault requires a fault spec (e.g., short:MOSI:SCK).");
                return 2;
            }

            injectFault = cliArgs[++i];
            break;
        case "--fst":
            if (i + 1 >= cliArgs.Length)
            {
                Console.Error.WriteLine("--fst requires an output .fst file path.");
                return 2;
            }

            fstFile = cliArgs[++i];
            break;
        case "--algorithm":
            if (i + 1 >= cliArgs.Length)
            {
                Console.Error.WriteLine("--algorithm requires modified_counting, true_complement, walking1, or walking0.");
                return 2;
            }

            algorithm = cliArgs[++i];
            break;
        case "--cycles":
            if (i + 1 >= cliArgs.Length || !int.TryParse(cliArgs[++i], out cycles))
            {
                Console.Error.WriteLine("--cycles requires an integer.");
                return 2;
            }

            break;
        case "--svf-out":
            if (i + 1 >= cliArgs.Length)
            {
                Console.Error.WriteLine("--svf-out requires an output .svf file path.");
                return 2;
            }

            svfOutFile = cliArgs[++i];
            break;
        case "--include-connectivity":
            includeConnectivity = true;
            break;
        case "--no-erase":
            noErase = true;
            break;
        case "--address":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--address requires a value."); return 2; }
            flashAddress = cliArgs[++i];
            break;
        case "--page":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--page requires a value."); return 2; }
            flashPage = cliArgs[++i];
            break;
        case "--column":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--column requires a value."); return 2; }
            flashColumn = cliArgs[++i];
            break;
        case "--hex":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--hex requires a hex byte string."); return 2; }
            flashHex = cliArgs[++i];
            break;
        case "--length":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--length requires a byte count."); return 2; }
            flashLength = cliArgs[++i];
            break;
        case "--block":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--block requires a block number."); return 2; }
            flashBlock = cliArgs[++i];
            break;
        case "--count":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--count requires a block count."); return 2; }
            flashCount = cliArgs[++i];
            break;
        case "--file":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--file requires an image file path."); return 2; }
            flashFile = cliArgs[++i];
            break;
        case "--out":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--out requires an output file path."); return 2; }
            flashOut = cliArgs[++i];
            break;
        case "--chip":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--chip requires a chip name from the board file."); return 2; }
            chipName = cliArgs[++i];
            break;
        case "--include-spare":
            includeSpare = true;
            break;
        case "--ignore-bad-blocks":
            ignoreBadBlocks = true;
            break;
        case "--unlock":
            unlock = true;
            break;
        case "--probe":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--probe requires a probe URI (e.g. ftdi://ft2232/A, usb://auto, xvc://127.0.0.1:2542)."); return 2; }
            probeUri = cliArgs[++i];
            break;
        case "--bsdl":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--bsdl requires a path to a .bsd/.bsdl file."); return 2; }
            bsdlFile = cliArgs[++i];
            break;
        case "--board-file":
            if (i + 1 >= cliArgs.Length) { Console.Error.WriteLine("--board-file requires a path to a board JSON file."); return 2; }
            boardFile = cliArgs[++i];
            break;
        case "--clock-hz":
            if (i + 1 >= cliArgs.Length || !uint.TryParse(cliArgs[++i], out uint parsedClock) || parsedClock == 0)
            {
                Console.Error.WriteLine("--clock-hz requires a positive integer.");
                return 2;
            }

            clockHz = parsedClock;
            break;
        default:
            positional.Add(arg);
            break;
    }
}

if (positional.Count == 0)
{
    Console.Error.WriteLine("missing command. Run with --help for usage.");
    return 2;
}

JtagHostContext host;
if (probeUri is not null || bsdlFile is not null || boardFile is not null)
{
    if (!JtagHostContext.FromHardwareConfig(probeUri, bsdlFile, boardFile, granted, clockHz)
        .TryGetValue(out JtagHostContext? hwHost, out JtagError? cfgErr))
    {
        Console.Error.WriteLine($"{cfgErr.Code}: {cfgErr.Message}");
        return 2;
    }

    host = hwHost;
}
else if (board is not null)
{
    if (string.Equals(board, "copper-bench", StringComparison.OrdinalIgnoreCase))
    {
        host = JtagHostContext.CopperBenchSimulated(granted);
    }
    else if (string.Equals(board, "interconnect-bench", StringComparison.OrdinalIgnoreCase))
    {
        host = JtagHostContext.InterconnectBenchSimulated(granted);
    }
    else if (string.Equals(board, "tang-primer-20k-dock", StringComparison.OrdinalIgnoreCase))
    {
        host = JtagHostContext.TangPrimer20kDockSimulated(granted);
    }
    else if (string.Equals(board, "tang-primer-20k", StringComparison.OrdinalIgnoreCase))
    {
        host = JtagHostContext.ReadOnlySimulated.WithGranted(granted);
    }
    else
    {
        Console.Error.WriteLine($"unknown board '{board}'. Use 'copper-bench', 'interconnect-bench', 'tang-primer-20k-dock', or 'tang-primer-20k'.");
        return 2;
    }
}
else if (positional[0] is "copper" or "run" or "flash" or "memory")
{
    host = JtagHostContext.CopperBenchSimulated(granted);
}
else if (positional[0] == "atpg")
{
    host = JtagHostContext.InterconnectBenchSimulated(granted);
}
else
{
    host = JtagHostContext.ReadOnlySimulated.WithGranted(granted);
}

switch (positional[0])
{
    case "info":
        return Print(await new JtagCommandRegistry(host).InvokeAsync("system.info", new Dictionary<string, string>()), json);

    case "probe" when positional.Count >= 2 && positional[1] == "scan":
        return Print(await new JtagCommandRegistry(host).InvokeAsync("probe.scan", new Dictionary<string, string>()), json);

    case "preflight":
    {
        if (positional.Count < 2 || !File.Exists(positional[1]))
        {
            Console.Error.WriteLine("preflight requires an existing script path.");
            return 2;
        }

        var cmdArgs = new Dictionary<string, string>
        {
            ["source"] = File.ReadAllText(positional[1]),
            ["fileName"] = Path.GetFileName(positional[1]),
        };
        if (simulate)
            cmdArgs["simulate"] = "true";
        if (!string.IsNullOrWhiteSpace(injectFault))
            cmdArgs["fault"] = injectFault;

        JtagHostContext cliHost = host;
        if (!string.IsNullOrWhiteSpace(fstFile))
        {
            string fullFst = Path.GetFullPath(fstFile);
            cliHost = host with { WorkspaceRoot = Path.GetDirectoryName(fullFst) ?? Directory.GetCurrentDirectory() };
            cmdArgs["fstPath"] = fullFst;
        }

        return Print(await new JtagCommandRegistry(cliHost).InvokeAsync("cameo.preflight", cmdArgs), json);
    }

    case "run":
    {
        if (positional.Count < 2 || !File.Exists(positional[1]))
        {
            Console.Error.WriteLine("run requires an existing script path.");
            return 2;
        }

        var cmdArgs = new Dictionary<string, string>
        {
            ["source"] = File.ReadAllText(positional[1]),
            ["fileName"] = Path.GetFileName(positional[1]),
        };
        if (!string.IsNullOrWhiteSpace(injectFault))
            cmdArgs["fault"] = injectFault;

        JtagHostContext cliHost = host;
        if (!string.IsNullOrWhiteSpace(fstFile))
        {
            string fullFst = Path.GetFullPath(fstFile);
            cliHost = host with { WorkspaceRoot = Path.GetDirectoryName(fullFst) ?? Directory.GetCurrentDirectory() };
            cmdArgs["fstPath"] = fullFst;
        }

        return Print(await new JtagCommandRegistry(cliHost).InvokeAsync("cameo.run", cmdArgs), json);
    }

    case "cameo" when positional.Count >= 2 && positional[1] == "prelude":
        Console.Out.Write(CameoJtagEngine.GetTypePrelude());
        return 0;

    case "bsdl" when positional.Count >= 3 && positional[1] == "parse":
    {
        // The operator named this file explicitly, so its directory is the workspace for this one call.
        string full = Path.GetFullPath(positional[2]);
        var cliHost = host with { WorkspaceRoot = Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory() };
        return Print(await new JtagCommandRegistry(cliHost).InvokeAsync("bsdl.parse", new Dictionary<string, string> { ["path"] = full }), json);
    }

    case "chain" when positional.Count >= 2 && positional[1] == "scan":
        return Print(await new JtagCommandRegistry(host).InvokeAsync("chain.scan", new Dictionary<string, string>()), json);

    case "pin" when positional.Count >= 2 && positional[1] == "sample":
        return Print(await new JtagCommandRegistry(host).InvokeAsync("pin.sample",
            new Dictionary<string, string> { ["tap"] = tap.ToString(System.Globalization.CultureInfo.InvariantCulture) }), json);

    case "netlist" when positional.Count >= 5 && positional[1] == "safety":
    {
        if (!File.Exists(positional[3]))
        {
            Console.Error.WriteLine($"netlist file '{positional[3]}' not found.");
            return 2;
        }

        return Print(await new JtagCommandRegistry(host).InvokeAsync("netlist.safety_check", new Dictionary<string, string>
        {
            ["format"] = positional[2],
            ["source"] = File.ReadAllText(positional[3]),
            ["refdes"] = positional[4],
        }), json);
    }

    case "copper" when positional.Count >= 2:
    {
        string? commandId = positional[1] switch
        {
            "spi-nor" => "copper.verify_spi_nor",
            "spi-nand" => "copper.verify_spi_nand",
            "onfi-nand" => "copper.verify_onfi_nand",
            "i2c-scan" => "copper.scan_i2c",
            "all" => "copper.check_all",
            _ => null,
        };
        if (commandId is null)
        {
            Console.Error.WriteLine($"unknown copper command '{positional[1]}'. Use all, spi-nor, spi-nand, onfi-nand, or i2c-scan.");
            return 2;
        }

        var cmdArgs = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(injectFault))
            cmdArgs["fault"] = injectFault;

        JtagHostContext cliHost = host;
        if (commandId == "copper.verify_spi_nor" && !string.IsNullOrWhiteSpace(fstFile))
        {
            string fullFst = Path.GetFullPath(fstFile);
            cliHost = host with { WorkspaceRoot = Path.GetDirectoryName(fullFst) ?? Directory.GetCurrentDirectory() };
            cmdArgs["fstPath"] = fullFst;
        }

        if (commandId == "copper.check_all" && !string.IsNullOrWhiteSpace(chipName))
            cmdArgs["chip"] = chipName;
        RailwayForge.Result<string, JtagError> checkedChips = await new JtagCommandRegistry(cliHost).InvokeAsync(commandId, cmdArgs);
        int exitCode = Print(checkedChips, json);

        // A faulty chip is a normal result, but scripts need to see it.
        return exitCode == 0 && commandId == "copper.check_all" && checkedChips.TryGetValue(out string? checkJson, out _)
            && JsonDocument.Parse(checkJson).RootElement.GetProperty("failed").GetInt32() > 0
            ? 1
            : exitCode;
    }

    case "memory" when positional.Count >= 2:
    {
        if (positional[1] is not ("read" or "write" or "test"))
        {
            Console.Error.WriteLine($"unknown memory subcommand '{positional[1]}'. Use read, write, or test.");
            return 2;
        }

        var cmdArgs = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(chipName)) cmdArgs["chip"] = chipName;
        if (!string.IsNullOrWhiteSpace(flashAddress)) cmdArgs["address"] = flashAddress;
        if (!string.IsNullOrWhiteSpace(flashLength)) cmdArgs["length"] = flashLength;
        if (!string.IsNullOrWhiteSpace(flashHex)) cmdArgs["hexData"] = flashHex;
        if (!string.IsNullOrWhiteSpace(injectFault)) cmdArgs["fault"] = injectFault;
        JtagHostContext cliHost = host;
        if (!string.IsNullOrWhiteSpace(flashFile))
        {
            // The operator named this file explicitly, so its directory is the workspace for this one call.
            string full = Path.GetFullPath(flashFile);
            cliHost = host with { WorkspaceRoot = Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory() };
            cmdArgs["path"] = full;
        }

        return Print(await new JtagCommandRegistry(cliHost).InvokeAsync("memory." + positional[1], cmdArgs), json);
    }

    case "atpg" when positional.Count >= 2:
    {
        var cmdArgs = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(injectFault))
            cmdArgs["fault"] = injectFault;

        JtagHostContext cliHost = host;
        switch (positional[1])
        {
            case "run":
                if (!string.IsNullOrWhiteSpace(algorithm))
                    cmdArgs["algorithm"] = algorithm;
                if (!string.IsNullOrWhiteSpace(svfOutFile))
                {
                    string fullSvf = Path.GetFullPath(svfOutFile);
                    cliHost = host with { WorkspaceRoot = Path.GetDirectoryName(fullSvf) ?? Directory.GetCurrentDirectory() };
                    cmdArgs["svfOut"] = fullSvf;
                }

                return Print(await new JtagCommandRegistry(cliHost).InvokeAsync("atpg.run", cmdArgs), json);

            case "discover-nets":
                return Print(await new JtagCommandRegistry(cliHost).InvokeAsync("atpg.discover_nets", cmdArgs), json);

            case "buzz":
                if (positional.Count < 3)
                {
                    Console.Error.WriteLine("atpg buzz requires a pin or port name.");
                    return 2;
                }

                cmdArgs["pin"] = positional[2];
                cmdArgs["tap"] = tap.ToString(System.Globalization.CultureInfo.InvariantCulture);
                cmdArgs["cycles"] = cycles.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Print(await new JtagCommandRegistry(cliHost).InvokeAsync("atpg.buzz", cmdArgs), json);

            case "golden-capture":
                if (includeConnectivity)
                    cmdArgs["includeConnectivity"] = "true";
                return Print(await new JtagCommandRegistry(cliHost).InvokeAsync("atpg.golden_capture", cmdArgs), json);

            case "golden-diff":
                if (positional.Count < 4 || !File.Exists(positional[2]) || !File.Exists(positional[3]))
                {
                    Console.Error.WriteLine("atpg golden-diff requires two existing signature JSON files.");
                    return 2;
                }

                cmdArgs["golden"] = File.ReadAllText(positional[2]);
                cmdArgs["candidate"] = File.ReadAllText(positional[3]);
                return Print(await new JtagCommandRegistry(cliHost).InvokeAsync("atpg.golden_diff", cmdArgs), json);

            default:
                Console.Error.WriteLine($"unknown atpg subcommand '{positional[1]}'. Use run, discover-nets, buzz, golden-capture, or golden-diff.");
                return 2;
        }
    }

    case "svf" when positional.Count >= 3 && positional[1] == "parse":
    {
        string full = Path.GetFullPath(positional[2]);
        var cliHost = host with { WorkspaceRoot = Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory() };
        return Print(await new JtagCommandRegistry(cliHost).InvokeAsync("svf.parse", new Dictionary<string, string> { ["path"] = full }), json);
    }

    case "flash" when positional.Count >= 2:
    {
        var cmdArgs = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(flashHex)) cmdArgs["hexData"] = flashHex;
        if (!string.IsNullOrWhiteSpace(injectFault)) cmdArgs["fault"] = injectFault;
        if (noErase) cmdArgs["erase"] = "false";

        if (positional[1] == "program-nor")
        {
            if (!string.IsNullOrWhiteSpace(flashAddress)) cmdArgs["address"] = flashAddress;
            return Print(await new JtagCommandRegistry(host).InvokeAsync("flash.program_nor", cmdArgs), json);
        }

        if (positional[1] == "program-nand")
        {
            if (!string.IsNullOrWhiteSpace(flashPage)) cmdArgs["page"] = flashPage;
            if (!string.IsNullOrWhiteSpace(flashColumn)) cmdArgs["column"] = flashColumn;
            if (unlock) cmdArgs["unlock"] = "true";
            if (ignoreBadBlocks) cmdArgs["ignoreBadBlocks"] = "true";
            return Print(await new JtagCommandRegistry(host).InvokeAsync("flash.program_nand", cmdArgs), json);
        }

        string? onfiCommand = positional[1] switch
        {
            "read-onfi" => "flash.read_onfi_nand",
            "erase-onfi" => "flash.erase_onfi_nand",
            "program-onfi" => "flash.program_onfi_nand",
            _ => null,
        };
        if (onfiCommand is not null)
        {
            if (!string.IsNullOrWhiteSpace(flashPage)) cmdArgs["page"] = flashPage;
            if (!string.IsNullOrWhiteSpace(flashColumn)) cmdArgs["column"] = flashColumn;
            if (!string.IsNullOrWhiteSpace(flashLength)) cmdArgs["length"] = flashLength;
            if (!string.IsNullOrWhiteSpace(flashBlock)) cmdArgs["block"] = flashBlock;
            if (!string.IsNullOrWhiteSpace(flashCount)) cmdArgs["count"] = flashCount;
            if (includeSpare) cmdArgs["includeSpare"] = "true";
            if (ignoreBadBlocks) cmdArgs["ignoreBadBlocks"] = "true";

            // The operator named this file explicitly, so its directory is the workspace for this one call.
            JtagHostContext cliHost = host;
            (string key, string? named) = onfiCommand == "flash.read_onfi_nand" ? ("outPath", flashOut) : ("path", flashFile);
            if (!string.IsNullOrWhiteSpace(named))
            {
                string full = Path.GetFullPath(named);
                cliHost = host with { WorkspaceRoot = Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory() };
                cmdArgs[key] = full;
            }

            return Print(await new JtagCommandRegistry(cliHost).InvokeAsync(onfiCommand, cmdArgs), json);
        }

        Console.Error.WriteLine($"unknown flash subcommand '{positional[1]}'. Use program-nor, program-nand, read-onfi, erase-onfi, or program-onfi.");
        return 2;
    }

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
