using System.Diagnostics;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Transports;
using LogForge.StaticLogger;

namespace JTAGForge.Tap;

/// <summary>One recorded transport batch.</summary>
/// <param name="Sequence">1-based batch sequence number.</param>
/// <param name="OpCount">Number of primitive operations in the batch.</param>
/// <param name="ShiftedBits">Total bits shifted by <c>ShiftBits</c> operations.</param>
/// <param name="CapturedTdoBytes">Bytes of TDO capture the batch requested.</param>
/// <param name="ElapsedMicroseconds">Wall-clock time the transport took.</param>
/// <param name="Succeeded">Whether the transport reported success.</param>
public sealed record class WireTraceEntry(
    long Sequence,
    int OpCount,
    int ShiftedBits,
    int CapturedTdoBytes,
    double ElapsedMicroseconds,
    bool Succeeded);

/// <summary>
/// Transport decorator that records every batch (and logs it through LogForge) so tests and operators can prove
/// how many round trips an operation used.
/// <satisfies id="JF-TAP-002"/>
/// <satisfies id="JF-OBS-001"/>
/// </summary>
/// <param name="inner">Wrapped transport.</param>
public sealed class WireTraceRecorder(IBatchedJtagTransport inner) : IBatchedJtagTransport
{
    private readonly List<WireTraceEntry> entries = [];

    /// <summary>All recorded batches in order.</summary>
    public IReadOnlyList<WireTraceEntry> Entries => entries;

    /// <summary>Number of batches executed through this recorder.</summary>
    public int BatchCount => entries.Count;

    /// <inheritdoc />
    public AdapterCapabilities Capabilities => inner.Capabilities;

    /// <inheritdoc />
    public TapState CurrentState => inner.CurrentState;

    /// <inheritdoc />
    public ValueTask<FpgaLoader.Abstractions.Commands.CommandResult<uint>> SetClockHzAsync(uint requestedHz, CancellationToken cancellationToken) =>
        inner.SetClockHzAsync(requestedHz, cancellationToken);

    /// <inheritdoc />
    public ValueTask<FpgaLoader.Abstractions.Commands.CommandResult<FpgaLoader.Abstractions.Commands.Unit>> ResetToIdleAsync(CancellationToken cancellationToken) =>
        inner.ResetToIdleAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<FpgaLoader.Abstractions.Commands.CommandResult<JtagBatchResult>> ExecuteBatchAsync(JtagBatch batch, CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        var result = await inner.ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
        double micros = Stopwatch.GetElapsedTime(start).TotalMicroseconds;

        int shifted = 0;
        foreach (JtagOp op in batch.Ops)
        {
            if (op.Kind == JtagOpKind.ShiftBits)
                shifted += op.BitCount;
        }

        var entry = new WireTraceEntry(entries.Count + 1, batch.Ops.Count, shifted, batch.ExpectedTdoBufferLength, micros, result.IsSuccess);
        entries.Add(entry);
        Log.Debug("jtag.batch", ("seq", entry.Sequence), ("ops", entry.OpCount), ("shiftedBits", entry.ShiftedBits), ("ok", entry.Succeeded));
        return result;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
