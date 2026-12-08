using JTAGForge.Bsdl;
using RailwayForge;
using Xunit;

namespace JTAGForge.UnitTests;

internal static class TestModels
{
    public static BsdlModel ValidModel() => new(
        "TEST_DEVICE",
        4,
        [new("BYPASS", "11111"), new("SAMPLE", "00001"), new("EXTEST", "00000")],
        [
            new(0, "BC_1", "IO1", BsdlCellFunction.Output3, 'X', ControlCell: 1, DisableValue: '1'),
            new(1, "BC_1", "*", BsdlCellFunction.Control, '1'),
            new(2, "BC_1", "IO1", BsdlCellFunction.Input, 'X'),
            new(3, "BC_1", "IO2", BsdlCellFunction.Input, 'X'),
        ],
        new Dictionary<string, string> { ["IO1"] = "L14", ["IO2"] = "L16" });
}

/// <summary>Railroad error tests.</summary>
public class RailwayErrorTests
{
    /// <verifies id="JF-RAIL-001"/>
    [Fact]
    public void Closed_error_hierarchy_maps_exhaustively_to_codes()
    {
        JtagError[] errors =
        [
            new JtagError.Validation("f", "m"),
            new JtagError.BsdlParse(1, 2, "m"),
            new JtagError.SafetyViolation("p", "m"),
            new JtagError.Unauthorized("c", "m"),
            new JtagError.TransportFault("probe", "m"),
            new JtagError.DeviceMismatch("a", "b", "m"),
            new JtagError.OutcomeUnknown(new RecoveryReport("op", "probe", true, false, "g"), "m"),
            new JtagError.Cancelled("m"),
            new JtagError.Unexpected("m"),
        ];

        string[] codes = errors.Select(e => e switch
        {
            JtagError.Validation => "VALIDATION",
            JtagError.BsdlParse => "BSDL_PARSE",
            JtagError.SafetyViolation => "SAFETY_VIOLATION",
            JtagError.Unauthorized => "UNAUTHORIZED",
            JtagError.TransportFault => "TRANSPORT_FAULT",
            JtagError.DeviceMismatch => "DEVICE_MISMATCH",
            JtagError.OutcomeUnknown => "OUTCOME_UNKNOWN",
            JtagError.Cancelled => "CANCELLED",
            JtagError.Unexpected => "UNEXPECTED",
        }).ToArray();

        Assert.Equal(errors.Select(e => e.Code), codes);
    }

    /// <verifies id="JF-RAIL-002"/>
    [Fact]
    public void Outcome_unknown_carries_recovery_report()
    {
        var report = new RecoveryReport("flash.erase", "simulated://x", true, false, "Do not replay; reconcile first.");
        Result<Unit, JtagError> result = new JtagError.OutcomeUnknown(report, "timeout after write");

        Assert.True(result.TryGetError(out JtagError? error));
        var unknown = Assert.IsType<JtagError.OutcomeUnknown>(error);
        Assert.True(unknown.Report.SafeStateAttempted);
        Assert.False(unknown.Report.SafeStateConfirmed);
        Assert.Contains("replay", unknown.Report.Guidance);
    }
}

/// <summary>BSDL model validation tests.</summary>
public class BsdlValidationTests
{
    /// <verifies id="JF-BSDL-001"/>
    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Valid_model_passes()
    {
        var result = BsdlValidator.Validate(TestModels.ValidModel());
        Assert.True(result.TryGetValue(out BsdlModel? model, out _));
        Assert.Equal("TEST_DEVICE", model.Entity);
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Missing_extest_and_bypass_reported_together()
    {
        var m = TestModels.ValidModel() with { Instructions = [new("SAMPLE", "00001")] };
        var result = BsdlValidator.Validate(m);
        Assert.True(result.TryGetValue(out BsdlModel? _, out IReadOnlyList<JtagError>? errors) == false);
        Assert.Equal(2, errors.Count);
        Assert.Contains(errors, e => e.Message.Contains("EXTEST"));
        Assert.Contains(errors, e => e.Message.Contains("BYPASS"));
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Duplicate_and_out_of_range_cells_and_bad_control_cell_fail()
    {
        var m = TestModels.ValidModel() with
        {
            Cells =
            [
                new(0, "BC_1", "IO1", BsdlCellFunction.Output3, 'X', ControlCell: 9, DisableValue: '1'),
                new(0, "BC_1", "IO2", BsdlCellFunction.Input, 'X'),
                new(7, "BC_1", "IO3", BsdlCellFunction.Input, 'X'),
            ],
        };

        Assert.False(BsdlValidator.Validate(m).TryGetValue(out BsdlModel? _, out IReadOnlyList<JtagError>? errors));
        Assert.Contains(errors, e => e.Message.Contains("Duplicate cell index 0"));
        Assert.Contains(errors, e => e.Message.Contains("outside"));
        Assert.Contains(errors, e => e.Message.Contains("control cell 9"));
    }

    /// <verifies id="JF-BSDL-002"/>
    [Fact]
    public void Empty_entity_and_nonpositive_length_fail()
    {
        var m = TestModels.ValidModel() with { Entity = " ", BoundaryLength = 0, Cells = [] };
        Assert.False(BsdlValidator.Validate(m).TryGetValue(out BsdlModel? _, out IReadOnlyList<JtagError>? errors));
        Assert.Equal(2, errors.Count);
    }
}

/// <summary>Pin safety fence tests.</summary>
public class SafetyFenceTests
{
    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Forbidden_pin_rejected_and_user_io_allowed()
    {
        var policy = new PinSafetyPolicy(["GND", "VCC_3V3"]);

        Assert.True(policy.CheckCanDrive("L14").IsOk);
        Assert.True(policy.CheckCanDrive("gnd").TryGetError(out JtagError? error));
        Assert.IsType<JtagError.SafetyViolation>(error);
    }

    /// <verifies id="JF-SAFE-002"/>
    [Fact]
    public void Blank_pin_is_validation_error()
    {
        Assert.True(PinSafetyPolicy.Empty.CheckCanDrive("  ").TryGetError(out JtagError? error));
        Assert.IsType<JtagError.Validation>(error);
    }
}
