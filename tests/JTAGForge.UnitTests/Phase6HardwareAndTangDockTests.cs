using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;
using JTAGForge.CameoJtag;
using JTAGForge.Cli;
using JTAGForge.Commands;
using JTAGForge.Netlist;
using JTAGForge.Sdk;
using JTAGForge.Tap;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>
/// Phase 6 tests covering hardware probe URI validation, Tang Primer 20K Dock board definition &amp; safety fence,
/// Cameo-JTAG LED cycling with SharpUnits <c>jtag.sleep</c>, and a live loopback TCP XVC 1.0 transport round-trip
/// (simulated / loopback-TCP evidence, not physical bench hardware).
/// </summary>
public class Phase6HardwareAndTangDockTests
{
    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Tang_primer_20k_dock_board_definition_loads_and_locks_clock_and_ddr3_pins()
    {
        string boardPath = Path.Combine(AppContext.BaseDirectory, "boards", "tang-primer-20k-dock.json");
        BoardDefinition def = Ok(BoardDefinition.ParseFile(boardPath));

        Assert.Equal("tang-primer-20k-dock", def.Name);
        Assert.Equal("ftdi://ft2232/A", def.DefaultProbe);
        Assert.Equal(6_000_000u, def.DefaultClockHz);
        Assert.Equal("L16", def.PinAliases["led0"]);
        Assert.Equal("C13", def.PinAliases["led5"]);
        Assert.Equal("T10", def.PinAliases["btn0"]);

        PinSafetyPolicy fence = def.CompileSafetyPolicy();
        Assert.True(fence.CheckCanDrive("L16").IsOk);
        Assert.True(fence.CheckCanDrive("C13").IsOk);
        Assert.IsType<JtagError.SafetyViolation>(Err(fence.CheckCanDrive("H11")));
        Assert.IsType<JtagError.SafetyViolation>(Err(fence.CheckCanDrive("CLK27")));
        Assert.IsType<JtagError.SafetyViolation>(Err(fence.CheckCanDrive("F7"))); // DDR3 A0
        Assert.IsType<JtagError.SafetyViolation>(Err(fence.CheckCanDrive("B9"))); // DDR3 RESET#
        Assert.All(["C6", "B10", "T10", "A9"], pin => Assert.IsType<JtagError.SafetyViolation>(Err(fence.CheckCanDrive(pin)))); // TDO, RECONFIG_N, button, PHY clock
        Assert.Equal(("M9", "L10", "R10", "P10"), (def.Devices?.SpiNor?.Cs, def.Devices?.SpiNor?.Clk, def.Devices?.SpiNor?.Mosi, def.Devices?.SpiNor?.Miso));
    }

    /// <verifies id="JF-LANG-001"/>
    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Tang_20k_led_cycle_cameo_script_runs_on_simulated_dock_and_verifies_safety_fence()
    {
        string script = File.ReadAllText(FixturePath("tang20k_led_cycle.cameo"));
        JtagHostContext host = JtagHostContext.TangPrimer20kDockSimulated(
            JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive);
        var client = new JtagForgeClient(host);

        CameoExecutionReport report = Ok(client.RunCameoScript(script, "tang20k_led_cycle.cameo"));

        Assert.True(report.IsSimulated);
        Assert.True(report.AllAssertionsPassed, string.Join("; ", report.Assertions.Where(a => !a.Passed).Select(a => $"{a.Name}: {a.Detail}")));
        Assert.Equal(["CYCLED:12"], report.Values);
        Assert.Equal(12 * 150.0, report.TotalSleepMs, 6);
        Assert.True(report.HardwareBatchCount > 12);

        // SharpUnits compile-time dimension check: passing Volts to jtag.sleep must fail static checking.
        JtagError badUnit = Err(client.RunCameoScript("return jtag.sleep(3.3V).isOk()", "bad_sleep.cameo"));
        Assert.IsType<JtagError.Validation>(badUnit);
    }

    /// <verifies id="JF-TAP-002"/>
    /// <verifies id="JF-CMD-001"/>
    [Fact]
    public async Task Hardware_probe_registry_connects_over_real_tcp_xvc_and_runs_chain_scan_and_led_cycle()
    {
        // Spin up a minimal in-process XVC 1.0 TCP server backed by the simulated Tang 20K Dock TAP.
        using var server = new LoopbackXvcServer(BoundaryScanSimulatedTransport.CreateTangPrimer20kDockBench());
        string endpoint = $"xvc://127.0.0.1:{server.Port}";
        string bsdlPath = FixturePath("tang_primer_20k_dock_bench.bsd");
        string boardPath = Path.Combine(AppContext.BaseDirectory, "boards", "tang-primer-20k-dock.json");

        JtagHostContext host = Ok(JtagHostContext.FromHardwareConfig(
            endpoint, bsdlPath, boardPath, JtagCapabilities.ReadOnly | JtagCapabilities.ExtestDrive, clockHz: 2_000_000));
        var client = new JtagForgeClient(host);

        IReadOnlyList<DiscoveredDevice> devices = Ok(await client.ScanChainAsync());
        DiscoveredDevice tap = Assert.Single(devices);
        Assert.Equal(0x0000081Bu, tap.IdCode);
        Assert.Equal("TANG_PRIMER_20K_DOCK_BENCH", tap.MatchedEntity);

        // The described flash resolves against the model. Nothing is modelled behind the pins, so the check must fail.
        Assert.IsType<JtagError.DeviceMismatch>(Err(await client.VerifySpiNorAsync()));

        // Also run a fast GPIO LED toggle script over the live TCP XVC socket!
        const string quickLedScript = """
            let gpio = jtag.gpio(0)
            return match gpio {
                Ok(g) => {
                    let on = g.write_pin(jtag.pin_alias("led0"), false)
                    let rd = g.read_pin(jtag.pin_alias("led0"))
                    let rel = g.release_pin(jtag.pin_alias("led0"))
                    let clkBlocked = match g.write_pin("H11", true) {
                        Ok(_) => false,
                        Err(e) => e.code == "SAFETY_VIOLATION"
                    }
                    return on.isOk() && rd.isOk() && !rd.value() && rel.isOk() && clkBlocked
                },
                Err(_) => false
            }
            """;

        CameoExecutionReport report = Ok(client.RunCameoScript(quickLedScript, "xvc_led.cameo"));
        Assert.False(report.IsSimulated); // xvc:// is treated as a real hardware/network probe endpoint
        Assert.Equal(["true"], report.Values);
        Assert.True(report.HardwareBatchCount >= 3);
    }

    /// <verifies id="JF-MCP-001"/>
    /// <verifies id="JF-TAP-002"/>
    [Fact]
    public async Task Hardware_config_validates_endpoints_and_mcp_exposes_probe_scan()
    {
        Assert.IsType<JtagError.Validation>(Err(JtagHostContext.FromHardwareConfig("http://bad-scheme")));
        Assert.IsType<JtagError.Validation>(Err(JtagHostContext.FromHardwareConfig("ftdi://ft2232/A", bsdlPath: "nonexistent_vendor.bsd")));
        Assert.IsType<JtagError.Validation>(Err(JtagHostContext.FromHardwareConfig("ftdi://ft2232/A", boardFilePath: "nonexistent_board.json")));

        var outWriter = new StringWriter();
        await McpServer.RunAsync(
            new JtagCommandRegistry(JtagHostContext.TangPrimer20kDockSimulated()),
            new StringReader("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""),
            outWriter,
            new StringWriter());

        JsonNode resp = JsonNode.Parse(outWriter.ToString().Trim())!;
        string[] tools = resp["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToArray();
        Assert.Contains("probe.scan", tools);
    }

    /// <summary>Minimal in-process XVC 1.0 TCP server bridging shift: frames onto a SimulatedBsdlTap transport.</summary>
    internal sealed class LoopbackXvcServer : IDisposable
    {
        private readonly BoundaryScanSimulatedTransport backend;
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptTask;

        public LoopbackXvcServer(BoundaryScanSimulatedTransport backend)
        {
            this.backend = backend;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptTask = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { break; }

                _ = Task.Run(() => ServeClientAsync(client));
            }
        }

        private async Task ServeClientAsync(TcpClient client)
        {
            using (client)
            using (NetworkStream stream = client.GetStream())
            {
                var cmdBuf = new byte[16];
                while (!cts.IsCancellationRequested)
                {
                    string? verb = await ReadVerbAsync(stream, cts.Token).ConfigureAwait(false);
                    if (verb is null) break;

                    if (verb == "getinfo:")
                    {
                        byte[] banner = Encoding.ASCII.GetBytes("xvcServer_v1.0:4096\n");
                        await stream.WriteAsync(banner, cts.Token).ConfigureAwait(false);
                    }
                    else if (verb == "settck:")
                    {
                        await ReadExactAsync(stream, cmdBuf.AsMemory(0, 4), cts.Token).ConfigureAwait(false);
                        await stream.WriteAsync(cmdBuf.AsMemory(0, 4), cts.Token).ConfigureAwait(false);
                    }
                    else if (verb == "shift:")
                    {
                        await ReadExactAsync(stream, cmdBuf.AsMemory(0, 4), cts.Token).ConfigureAwait(false);
                        int bitCount = BinaryPrimitives.ReadInt32LittleEndian(cmdBuf.AsSpan(0, 4));
                        int byteCount = (bitCount + 7) / 8;
                        byte[] tms = new byte[byteCount];
                        byte[] tdi = new byte[byteCount];
                        await ReadExactAsync(stream, tms, cts.Token).ConfigureAwait(false);
                        await ReadExactAsync(stream, tdi, cts.Token).ConfigureAwait(false);

                        byte[] tdo = ClockRawBits(bitCount, tms, tdi);
                        await stream.WriteAsync(tdo, cts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        break;
                    }
                }
            }
        }

        private byte[] ClockRawBits(int bitCount, byte[] tms, byte[] tdi)
        {
            // Execute raw TMS/TDI bit-by-bit through BoundaryScanSimulatedTransport's TAP state machine.
            byte[] tdo = new byte[(bitCount + 7) / 8];
            for (int b = 0; b < bitCount; b++)
            {
                bool tmsBit = ((tms[b >> 3] >> (b & 7)) & 1) != 0;
                bool tdiBit = ((tdi[b >> 3] >> (b & 7)) & 1) != 0;
                TapState cur = backend.CurrentState;
                TapState next = TapFsm.NextState(cur, tmsBit);

                if (cur is TapState.ShiftDr or TapState.ShiftIr)
                {
                    var op = new JtagOp(JtagOpKind.ShiftBits, cur, 1, 0, 0, CaptureTdo: true, ExitShiftOnLastBit: tmsBit);
                    var batch = new JtagBatch([op], new byte[] { tdiBit ? (byte)1 : (byte)0 }, 1);
                    var res = backend.ExecuteBatchAsync(batch, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                    if (res.IsSuccess && (res.Value!.TdoBuffer[0] & 1) != 0)
                        tdo[b >> 3] |= (byte)(1 << (b & 7));
                }
                else
                {
                    var op = new JtagOp(JtagOpKind.StateMove, next, 1, 0, 0, CaptureTdo: false, ExitShiftOnLastBit: false);
                    var batch = new JtagBatch([op], new byte[] { tmsBit ? (byte)1 : (byte)0 }, 0);
                    _ = backend.ExecuteBatchAsync(batch, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                }
            }

            return tdo;
        }

        private static async ValueTask<string?> ReadVerbAsync(NetworkStream stream, CancellationToken ct)
        {
            var sb = new StringBuilder(16);
            byte[] one = new byte[1];
            while (sb.Length < 16)
            {
                int n = await stream.ReadAsync(one, ct).ConfigureAwait(false);
                if (n <= 0) return null;
                char c = (char)one[0];
                sb.Append(c);
                if (c == ':') return sb.ToString();
            }

            return null;
        }

        private static async ValueTask ReadExactAsync(NetworkStream stream, Memory<byte> dst, CancellationToken ct)
        {
            int offset = 0;
            while (offset < dst.Length)
            {
                int n = await stream.ReadAsync(dst[offset..], ct).ConfigureAwait(false);
                if (n <= 0) throw new EndOfStreamException();
                offset += n;
            }
        }

        public void Dispose()
        {
            cts.Cancel();
            listener.Stop();
            try { acceptTask.Wait(500); } catch { }
            cts.Dispose();
        }
    }
}
