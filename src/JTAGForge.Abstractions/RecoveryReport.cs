namespace JTAGForge;

/// <summary>Describes what is known after a hardware operation with an unknown outcome.</summary>
/// <param name="OperationId">Identifier of the interrupted operation.</param>
/// <param name="ProbeId">Probe endpoint the operation targeted.</param>
/// <param name="SafeStateAttempted">Whether a safe-state (TRST/TLR) release was attempted.</param>
/// <param name="SafeStateConfirmed">Whether the safe state was confirmed reached.</param>
/// <param name="Guidance">Human-readable reconciliation guidance; the operation must not be replayed automatically.</param>
public sealed record class RecoveryReport(
    string OperationId,
    string ProbeId,
    bool SafeStateAttempted,
    bool SafeStateConfirmed,
    string Guidance);
