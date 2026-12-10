using CsCheck;
using JTAGForge.Bsdl;
using RailwayForge;
using Xunit;
using static JTAGForge.UnitTests.Fixtures;

namespace JTAGForge.UnitTests;

/// <summary>BSDL lexer/parser tests.</summary>
public class BsdlParserTests
{
    /// <verifies id="JF-BSDL-001"/>
    [Fact]
    public void Bench_bsdl_parses_into_a_complete_model()
    {
        BsdlModel m = Bench();

        Assert.Equal("GW2A_LV18PG256_BENCH", m.Entity);
        Assert.Equal(8, m.InstructionLength);
        Assert.Equal(18, m.BoundaryLength);
        Assert.Equal(18, m.Cells.Count);
        Assert.Equal("PG256", m.PhysicalPinMap);
        Assert.NotNull(m.Ports);
        Assert.Equal(11, m.Ports.Count);
        Assert.Equal("L14", m.PinMap["CS_N"]);
        Assert.Equal("K15", m.PinMap["MISO"]);
        Assert.Equal("XXXXXX01", m.InstructionCapture);
        Assert.NotNull(m.IdCode);
        Assert.True(m.IdCode.Matches(0x0000081Bu));
        Assert.False(m.IdCode.Matches(0x0000081Au));
        Assert.True(m.TryGetOpcode("EXTEST", out ulong extest));
        Assert.Equal(0UL, extest);
        Assert.True(m.TryGetOpcode("SAMPLE", out ulong sample));
        Assert.Equal(1UL, sample);
        Assert.True(m.TryGetOpcode("bypass", out ulong bypass));
        Assert.Equal(0xFFUL, bypass);
        Assert.False(m.Supports1149_6);

        BsdlCell outputCell = m.Cells[1];
        Assert.Equal(BsdlCellFunction.Output3, outputCell.Function);
        Assert.Equal(0, outputCell.ControlCell);
        Assert.Equal('1', outputCell.DisableValue);
        Assert.Equal("Z", outputCell.DisableResult);
    }

    /// <verifies id="JF-BSDL-001"/>
    [Fact]
    public void Ieee_1149_6_fixture_exercises_concatenation_vectors_and_shared_opcodes()
    {
        BsdlModel m = Ac();

        Assert.True(m.Supports1149_6);
        Assert.Equal("PKG64", m.PhysicalPinMap);

        // "SAMPLE/PRELOAD" registers both names with one opcode; the first of several EXTEST opcodes is used.
        Assert.True(m.TryGetOpcode("SAMPLE", out ulong sample));
        Assert.True(m.TryGetOpcode("PRELOAD", out ulong preload));
        Assert.Equal(sample, preload);
        Assert.True(m.TryGetOpcode("EXTEST", out ulong extest));
        Assert.Equal(0UL, extest);

        // "downto" vector maps the first listed pin to the left bound; "to" counts up.
        Assert.Equal("B1", m.PinMap["DOWN(3)"]);
        Assert.Equal("B4", m.PinMap["DOWN(0)"]);
        Assert.Equal("C1", m.PinMap["UP(0)"]);
        Assert.Equal("C2", m.PinMap["UP(1)"]);
        Assert.Equal("D1", m.PinMap["SER_P"]);

        // Don't-care IDCODE bits are ignored when matching.
        Assert.NotNull(m.IdCode);
        Assert.True(m.IdCode.Matches(0xA000101Fu));
        Assert.True(m.IdCode.Matches(0x5000101Fu));
        Assert.False(m.IdCode.Matches(0xA000101Eu));

        // "--" inside a string is text, not a comment.
        Assert.NotNull(m.DesignWarnings);
        Assert.Contains("--", m.DesignWarnings[0]);

        Assert.Equal(BsdlCellFunction.AcInput, m.Cells[5].Function);
        Assert.Equal(BsdlCellFunction.Internal, m.Cells[7].Function);
        Assert.Equal(BsdlPortDirection.Linkage, m.Ports!.Single(p => p.Name == "VDD").Direction);
        BsdlPort down = m.Ports!.Single(p => p.Name == "DOWN");
        Assert.True(down.IsVector);
        Assert.Equal(3, down.Msb);
        Assert.Equal(0, down.Lsb);
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Unterminated_string_reports_exact_line_and_column()
    {
        const string text = "entity X is\n  attribute A of X : entity is \"oops;\nend X;";
        int quoteColumn = text.Split('\n')[1].IndexOf('"') + 1;

        JtagError error = Err(BsdlParser.Parse(text));

        var parse = Assert.IsType<JtagError.BsdlParse>(error);
        Assert.Equal(2, parse.Line);
        Assert.Equal(quoteColumn, parse.Column);
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Unexpected_character_reports_position()
    {
        var parse = Assert.IsType<JtagError.BsdlParse>(Err(BsdlParser.Parse("entity X is @")));
        Assert.Equal(1, parse.Line);
        Assert.Equal(13, parse.Column);
    }

    /// <verifies id="JF-BSDL-002"/>
    [Theory]
    [InlineData("-- only a comment", "entity")]
    [InlineData("entity X is end X;", "INSTRUCTION_LENGTH")]
    public void Missing_pieces_are_parse_errors(string text, string expectedFragment)
    {
        var parse = Assert.IsType<JtagError.BsdlParse>(Err(BsdlParser.Parse(text)));
        Assert.Contains(expectedFragment, parse.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Boundary_length_must_match_the_cell_count()
    {
        string text = BenchText.Replace("BOUNDARY_LENGTH of GW2A_LV18PG256_BENCH : entity is 18", "BOUNDARY_LENGTH of GW2A_LV18PG256_BENCH : entity is 19");
        var parse = Assert.IsType<JtagError.BsdlParse>(Err(BsdlParser.Parse(text)));
        Assert.Contains("does not match", parse.Message);
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Opcode_width_mismatch_is_rejected_by_validation()
    {
        string text = BenchText.Replace("\"BYPASS  (11111111), \"", "\"BYPASS  (111), \"");
        var validation = Assert.IsType<JtagError.Validation>(Err(BsdlParser.Parse(text)));
        Assert.Contains("INSTRUCTION_LENGTH", validation.Message);
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Unknown_cell_function_is_a_parse_error()
    {
        string text = BenchText.Replace("controlr", "bogus");
        var parse = Assert.IsType<JtagError.BsdlParse>(Err(BsdlParser.Parse(text)));
        Assert.Contains("Unknown cell function", parse.Message);
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void ParseFile_reads_files_and_rejects_missing_ones()
    {
        Assert.IsType<JtagError.Validation>(Err(BsdlParser.ParseFile(Path("does-not-exist.bsd"))));
        Assert.True(BsdlParser.ParseFile(Path("gw2a_18_pg256_bench.bsd")).IsOk);
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Parser_never_throws_on_random_text()
    {
        Gen.String.Sample(s => { _ = BsdlParser.Parse(s); }, iter: 500);
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Parser_never_throws_on_mutated_valid_files()
    {
        string valid = BenchText;
        Gen.Int[0, int.MaxValue].Sample(seed =>
        {
            var rnd = new Random(seed);
            var chars = valid.ToCharArray().ToList();
            int edits = rnd.Next(1, 8);
            for (int i = 0; i < edits && chars.Count > 0; i++)
            {
                int pos = rnd.Next(chars.Count);
                switch (rnd.Next(3))
                {
                    case 0: chars.RemoveAt(pos); break;
                    case 1: chars.Insert(pos, "\"();:,&@\n-"[rnd.Next(10)]); break;
                    default: chars.RemoveRange(pos, Math.Min(rnd.Next(1, 40), chars.Count - pos)); break;
                }
            }

            _ = BsdlParser.Parse(new string(chars.ToArray()));
        }, iter: 400);
    }

    private static string Path(string name) => Fixtures.FixturePath(name);
}

/// <summary>Cell-graph tests.</summary>
public class BsdlCellGraphTests
{
    private static readonly PinSafetyPolicy NoFence = PinSafetyPolicy.Empty;

    /// <verifies id="JF-BSDL-001"/>
    [Fact]
    public void Graph_binds_pins_by_port_and_package_pin_case_insensitively()
    {
        var g = new BsdlCellGraph(Bench());

        Assert.Equal(7, g.Pins.Count);
        Assert.True(g.TryGetPin("L14", out PinCellBinding? byPackage));
        Assert.True(g.TryGetPin("cs_n", out PinCellBinding? byPort));
        Assert.Same(byPackage, byPort);
        Assert.Equal(1, byPort.OutputCell!.Index);
        Assert.Equal(2, byPort.InputCell!.Index);
        Assert.Equal(0, byPort.ControlCell!.Index);
        Assert.False(g.TryGetPin("NOPE", out _));
    }

    /// <verifies id="JF-SAFE-001"/>
    [Fact]
    public void Safe_frame_disables_every_output_and_holds_safe_values()
    {
        var g = new BsdlCellGraph(Bench());
        byte[] frame = g.BuildSafeBsrFrame();

        Assert.Equal(3, frame.Length);
        foreach (int control in new[] { 0, 3, 6, 10, 13, 16 })
            Assert.True(BsdlCellGraph.GetBit(frame, control), $"control cell {control} must disable its output");
        foreach (int other in new[] { 1, 2, 4, 5, 7, 8, 9, 11, 12, 14, 15, 17 })
            Assert.False(BsdlCellGraph.GetBit(frame, other), $"cell {other} safe value X maps to 0");
        Assert.True(g.VerifyFrameSafety(frame, new PinSafetyPolicy(["PWR_EN", "L14"])).IsOk);
    }

    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Drive_sets_output_and_enables_control_after_fence_approval()
    {
        var g = new BsdlCellGraph(Bench());
        byte[] frame = g.BuildSafeBsrFrame();

        Assert.True(g.ApplyPinDrive(frame, "L14", true, NoFence).IsOk);

        Assert.True(BsdlCellGraph.GetBit(frame, 1));
        Assert.False(BsdlCellGraph.GetBit(frame, 0));
        Assert.True(g.ApplyPinHiZ(frame, "CS_N").IsOk);
        Assert.True(BsdlCellGraph.GetBit(frame, 0));
    }

    /// <verifies id="JF-SAFE-002"/>
    [Theory]
    [InlineData("M1", "PWR_EN")]
    [InlineData("PWR_EN", "M1")]
    [InlineData("PWR_EN", "PWR_EN")]
    public void Fence_blocks_drive_when_either_port_or_package_pin_is_forbidden(string forbidden, string requested)
    {
        var g = new BsdlCellGraph(Bench());
        byte[] frame = g.BuildSafeBsrFrame();

        JtagError error = Err(g.ApplyPinDrive(frame, requested, true, new PinSafetyPolicy([forbidden])));

        Assert.IsType<JtagError.SafetyViolation>(error);
        Assert.True(BsdlCellGraph.GetBit(frame, 16), "a rejected drive must leave the frame untouched");
    }

    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Drive_rejects_input_only_and_unknown_pins()
    {
        var g = new BsdlCellGraph(Bench());
        byte[] frame = g.BuildSafeBsrFrame();

        Assert.IsType<JtagError.Validation>(Err(g.ApplyPinDrive(frame, "MISO", true, NoFence)));
        Assert.IsType<JtagError.Validation>(Err(g.ApplyPinDrive(frame, "NOPE", true, NoFence)));
        Assert.IsType<JtagError.Validation>(Err(g.ApplyPinHiZ(frame, "MISO")));
        Assert.IsType<JtagError.Validation>(Err(g.ApplyPinDrive(new byte[1], "L14", true, NoFence)));
    }

    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Frame_verification_catches_enabled_forbidden_outputs_by_port_or_package_pin()
    {
        var g = new BsdlCellGraph(Bench());
        byte[] frame = g.BuildSafeBsrFrame();
        Assert.True(g.ApplyPinDrive(frame, "PWR_EN", true, NoFence).IsOk);
        Assert.True(g.ApplyPinDrive(frame, "CS_N", false, NoFence).IsOk);

        Assert.IsType<JtagError.SafetyViolation>(Err(g.VerifyFrameSafety(frame, new PinSafetyPolicy(["PWR_EN"]))));
        Assert.IsType<JtagError.SafetyViolation>(Err(g.VerifyFrameSafety(frame, new PinSafetyPolicy(["M1"]))));
        Assert.IsType<JtagError.SafetyViolation>(Err(g.VerifyFrameSafety(frame, new PinSafetyPolicy(["L14"]))));
        Assert.True(g.VerifyFrameSafety(frame, new PinSafetyPolicy(["SCK"])).IsOk);
        Assert.IsType<JtagError.Validation>(Err(g.VerifyFrameSafety(new byte[1], NoFence)));
    }

    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Forbidden_pin_with_ungated_output_can_never_be_safe()
    {
        // The AC fixture's only output cell has a control cell, so build a model with an ungated Output2 pin.
        var model = new BsdlModel(
            "UNGATED", 2,
            [new("BYPASS", "11"), new("SAMPLE", "01"), new("EXTEST", "00")],
            [new(0, "BC_1", "OUT", BsdlCellFunction.Output2, '0'), new(1, "BC_1", "OUT", BsdlCellFunction.Input, 'X')],
            new Dictionary<string, string> { ["OUT"] = "A1" },
            InstructionLength: 2);
        var g = new BsdlCellGraph(model);

        Assert.IsType<JtagError.SafetyViolation>(Err(g.VerifyFrameSafety(g.BuildSafeBsrFrame(), new PinSafetyPolicy(["OUT"]))));
        Assert.True(g.VerifyFrameSafety(g.BuildSafeBsrFrame(), NoFence).IsOk);
    }

    /// <verifies id="JF-BSDL-001"/>
    [Fact]
    public void ReadPin_reads_the_input_cell_of_a_captured_frame()
    {
        var g = new BsdlCellGraph(Bench());
        byte[] captured = new byte[g.FrameBytes];
        BsdlCellGraph.SetBit(captured, 2, true);
        BsdlCellGraph.SetBit(captured, 9, true);

        Assert.True(Ok(g.ReadPin(captured, "CS_N")));
        Assert.True(Ok(g.ReadPin(captured, "K15")));
        Assert.False(Ok(g.ReadPin(captured, "SCK")));
        Assert.IsType<JtagError.Validation>(Err(g.ReadPin(captured, "NOPE")));
    }
}
