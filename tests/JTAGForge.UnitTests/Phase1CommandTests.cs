using System.Text.Json;
using JTAGForge.Bsdl;
using JTAGForge.Commands;
using JTAGForge.Sdk;
using JTAGForge.Tap;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>Phase 1 shared commands: bsdl.parse, chain.scan, pin.sample across registry, SDK and string adapters.</summary>
public class Phase1CommandTests
{
    private static readonly IReadOnlyDictionary<string, string> NoArgs = new Dictionary<string, string>();

    private static JtagHostContext HostWithFixtureRoot() =>
        JtagHostContext.ReadOnlySimulated with { WorkspaceRoot = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures") };

    /// <verifies id="JF-BSDL-001"/>
    /// <verifies id="JF-CMD-001"/>
    [Fact]
    public void Bsdl_parse_text_returns_a_summary()
    {
        var registry = new JtagCommandRegistry(JtagHostContext.ReadOnlySimulated);

        BsdlSummary s = Ok(registry.ParseBsdlText(BenchText));

        Assert.Equal("GW2A_LV18PG256_BENCH", s.Entity);
        Assert.Equal(18, s.BoundaryLength);
        Assert.Equal(8, s.InstructionLength);
        Assert.Equal(7, s.PinCount);
        Assert.Contains("EXTEST", s.Instructions);
        Assert.False(s.Supports1149_6);
        Assert.Equal("00000000000000000000100000011011", s.IdCode);
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Bsdl_parse_reports_parse_errors_through_the_command_layer()
    {
        var registry = new JtagCommandRegistry(JtagHostContext.ReadOnlySimulated);

        Assert.IsType<JtagError.BsdlParse>(Err(registry.ParseBsdlText("entity X is @")));
    }

    /// <verifies id="JF-MCP-001"/>
    [Fact]
    public void Bsdl_parse_file_is_confined_to_the_workspace_root_and_to_bsdl_extensions()
    {
        var registry = new JtagCommandRegistry(HostWithFixtureRoot());

        Assert.Equal("AC_TEST_DEVICE", Ok(registry.ParseBsdlFile("ac1149_6_sample.bsd")).Entity);
        Assert.IsType<JtagError.Validation>(Err(registry.ParseBsdlFile(@"..\JTAGForge.UnitTests.dll")));
        Assert.IsType<JtagError.Validation>(Err(registry.ParseBsdlFile(@"..\Fixtures\ac1149_6_sample.bsd.txt")));
        Assert.IsType<JtagError.Validation>(Err(registry.ParseBsdlFile(System.IO.Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts"))));
        string outside = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "JTAGForge.UnitTests.deps.json"));
        Assert.IsType<JtagError.Validation>(Err(registry.ParseBsdlFile(outside)));
    }

    /// <verifies id="JF-TAP-001"/>
    /// <verifies id="JF-CMD-001"/>
    [Fact]
    public async Task Chain_scan_discovers_the_pinned_bench_device()
    {
        var registry = new JtagCommandRegistry(JtagHostContext.ReadOnlySimulated);

        var devices = Ok(await registry.ScanChainAsync());

        DiscoveredDevice d = Assert.Single(devices);
        Assert.Equal(0x0000081Bu, d.IdCode);
        Assert.Equal("GW2A_LV18PG256_BENCH", d.MatchedEntity);
    }

    /// <verifies id="JF-TAP-001"/>
    [Fact]
    public async Task Pin_sample_reads_all_pins_without_driving()
    {
        var registry = new JtagCommandRegistry(JtagHostContext.ReadOnlySimulated);

        PinSampleResult sample = Ok(await registry.SamplePinsAsync());

        Assert.Equal(0, sample.Tap);
        Assert.Equal(7, sample.Pins.Count);
        Assert.All(sample.Pins.Values, level => Assert.False(level));
        Assert.Contains("LOOP_B", sample.Pins.Keys);
    }

    /// <verifies id="JF-TAP-001"/>
    [Fact]
    public async Task Pin_sample_rejects_an_unknown_tap_without_hardware_access()
    {
        int created = 0;
        var host = JtagHostContext.ReadOnlySimulated with
        {
            TransportFactory = () =>
            {
                created++;
                return BoundaryScanSimulatedTransport.CreateTangPrimer20kBench();
            },
        };
        var registry = new JtagCommandRegistry(host);

        Assert.IsType<JtagError.Validation>(Err(await registry.SamplePinsAsync(7)));
        Assert.Equal(1, created);
    }

    /// <verifies id="JF-CMD-001"/>
    [Fact]
    public async Task String_adapter_invokes_every_new_command_and_returns_json()
    {
        var registry = new JtagCommandRegistry(HostWithFixtureRoot());

        string chain = Ok(await registry.InvokeAsync("chain.scan", NoArgs));
        string sample = Ok(await registry.InvokeAsync("pin.sample", new Dictionary<string, string> { ["tap"] = "0" }));
        string parse = Ok(await registry.InvokeAsync("bsdl.parse", new Dictionary<string, string> { ["path"] = "ac1149_6_sample.bsd" }));
        string parseText = Ok(await registry.InvokeAsync("bsdl.parse", new Dictionary<string, string> { ["source"] = BenchText }));

        Assert.Contains("GW2A_LV18PG256_BENCH", chain);
        using (JsonDocument doc = JsonDocument.Parse(sample))
            Assert.True(doc.RootElement.GetProperty("pins").TryGetProperty("CS_N", out _));
        Assert.Contains("\"supports1149_6\":true", parse);
        Assert.Contains("\"boundaryLength\":18", parseText);
    }

    /// <verifies id="JF-CMD-001"/>
    [Fact]
    public async Task String_adapter_validates_arguments_of_new_commands()
    {
        var registry = new JtagCommandRegistry(JtagHostContext.ReadOnlySimulated);

        Assert.IsType<JtagError.Validation>(Err(await registry.InvokeAsync("pin.sample", new Dictionary<string, string> { ["tap"] = "x" })));
        Assert.IsType<JtagError.Validation>(Err(await registry.InvokeAsync("bsdl.parse", NoArgs)));
        Assert.IsType<JtagError.Validation>(Err(await registry.InvokeAsync("bsdl.validate", new Dictionary<string, string> { ["model"] = "{not json" })));
    }

    /// <verifies id="JF-MCP-001"/>
    [Fact]
    public async Task All_phase_one_commands_are_read_only_and_available_on_a_default_host()
    {
        var registry = new JtagCommandRegistry(JtagHostContext.ReadOnlySimulated);

        foreach (string id in new[] { "bsdl.parse", "chain.scan", "pin.sample" })
        {
            JtagCommandDescriptor d = registry.Descriptors.Single(x => x.Id == id);
            Assert.Equal(JtagCapabilities.ReadOnly, d.RequiredCapabilities);
        }

        Assert.True((await registry.ScanChainAsync()).IsOk);
    }

    /// <verifies id="JF-SDK-001"/>
    [Fact]
    public async Task Sdk_client_matches_registry_for_parse_scan_and_sample()
    {
        var host = HostWithFixtureRoot();
        var client = new JtagForgeClient(host);
        var registry = new JtagCommandRegistry(host);

        Assert.Equal(Ok(registry.ParseBsdlText(BenchText)).Entity, Ok(client.ParseBsdl(BenchText)).Entity);
        Assert.Equal("AC_TEST_DEVICE", Ok(client.ParseBsdlFile("ac1149_6_sample.bsd")).Entity);
        Assert.Equal(Ok(await registry.ScanChainAsync()).Count, Ok(await client.ScanChainAsync()).Count);
        Assert.Equal(Ok(await registry.SamplePinsAsync()).Pins.Count, Ok(await client.SamplePinsAsync()).Pins.Count);
    }
}
