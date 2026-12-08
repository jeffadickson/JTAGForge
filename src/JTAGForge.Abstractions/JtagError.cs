using System.Text.Json.Serialization;
using RailwayForge;

namespace JTAGForge;

/// <summary>
/// Closed railroad error hierarchy for every JTAGForge command, parser and driver.
/// <satisfies id="JF-RAIL-001"/>
/// <satisfies id="JF-RAIL-002"/>
/// </summary>
[JsonPolymorphic(InferClosedTypePolymorphism = true)]
public closed record class JtagError(string Code, string Message) : IForgeError
{
    /// <summary>Input or schema validation failure for <paramref name="Field"/>.</summary>
    public sealed record class Validation(string Field, string Message)
        : JtagError("VALIDATION", Message);

    /// <summary>BSDL text could not be parsed at the given location.</summary>
    public sealed record class BsdlParse(int Line, int Column, string Message)
        : JtagError("BSDL_PARSE", Message);

    /// <summary>The pin safety fence rejected a drive request before any TCK edge.</summary>
    public sealed record class SafetyViolation(string Pin, string Message)
        : JtagError("SAFETY_VIOLATION", Message);

    /// <summary>The host was not granted the capability required by the operation.</summary>
    public sealed record class Unauthorized(string Capability, string Message)
        : JtagError("UNAUTHORIZED", Message);

    /// <summary>The probe or transport failed before a mutating operation started.</summary>
    public sealed record class TransportFault(string Probe, string Message)
        : JtagError("TRANSPORT_FAULT", Message);

    /// <summary>A device did not identify as expected.</summary>
    public sealed record class DeviceMismatch(string Expected, string Actual, string Message)
        : JtagError("DEVICE_MISMATCH", Message);

    /// <summary>A mutating hardware operation may or may not have completed; never replay automatically.</summary>
    public sealed record class OutcomeUnknown(RecoveryReport Report, string Message)
        : JtagError("OUTCOME_UNKNOWN", Message);

    /// <summary>The operation was cancelled before it caused side effects.</summary>
    public sealed record class Cancelled(string Message)
        : JtagError("CANCELLED", Message);

    /// <summary>Unexpected fault.</summary>
    public sealed record class Unexpected(string Message, string? ExceptionType = null)
        : JtagError("UNEXPECTED", Message);
}
