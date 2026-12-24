using System.Diagnostics;

namespace JTAGForge.Devices;

/// <summary>
/// Bounds a busy poll by both a minimum number of polls and a wall-clock time. A poll count alone gives up too early on a
/// fast probe (a sector erase takes far longer than 64 status reads); time alone could give up after one poll on a slow one.
/// </summary>
internal sealed class BusyDeadline(int minimumPolls, TimeSpan timeout)
{
    private readonly long started = Stopwatch.GetTimestamp();
    private int polls;

    /// <summary>Returns true while another poll is allowed, and counts it.</summary>
    public bool TryPoll() => polls++ < minimumPolls || Stopwatch.GetElapsedTime(started) < timeout;
}
