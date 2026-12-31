using JuChuang.Models;

namespace JuChuang.Services;

internal enum BadgeCaptureStartResult
{
    Started,
    AlreadyRunning,
    CoolingDown,
    ConcurrencyLimited,
    Degraded,
}

internal enum BadgeCaptureStatus
{
    Completed,
    Unavailable,
    WindowHung,
    TimedOut,
    Skipped,
    Degraded,
}

internal readonly record struct BadgeCaptureAttempt(
    BadgeCaptureStatus Status,
    BadgeResult? Result,
    string? Diagnostic = null);

/// <summary>
/// Prevents repeated capture attempts for a client window while a native capture
/// is still running or during the cooldown after a timeout/unresponsive window,
/// enforces a global concurrency cap so hung PrintWindow threads cannot accumulate,
/// and degrades processes that repeatedly time out (T7).
/// </summary>
internal sealed class BadgeCaptureGate
{
    internal const int MaxGlobalInFlight = 4;
    internal const int ConsecutiveTimeoutsToDegrade = 3;

    private readonly object _sync = new();
    private readonly HashSet<(IntPtr Handle, int ProcessId)> _inFlight = [];
    private readonly Dictionary<(IntPtr Handle, int ProcessId), DateTime> _retryAfterUtc = [];
    private readonly Dictionary<int, int> _consecutiveTimeoutsByPid = [];
    private readonly HashSet<int> _degradedPids = [];
    private readonly List<(IntPtr Handle, int ProcessId)> _expiredScratch = [];

    internal int ActiveInFlightCount
    {
        get { lock (_sync) return _inFlight.Count; }
    }

    internal bool IsProcessDegraded(int processId)
    {
        lock (_sync) return _degradedPids.Contains(processId);
    }

    internal BadgeCaptureStartResult TryBegin(IntPtr handle, int processId, DateTime nowUtc)
    {
        var key = (handle, processId);
        lock (_sync)
        {
            if (_retryAfterUtc.Count > 0)
            {
                _expiredScratch.Clear();
                foreach (var item in _retryAfterUtc)
                {
                    if (item.Value <= nowUtc) _expiredScratch.Add(item.Key);
                }
                for (var i = 0; i < _expiredScratch.Count; i++)
                {
                    _retryAfterUtc.Remove(_expiredScratch[i]);
                }
                _expiredScratch.Clear();
            }

            if (processId > 0 && _degradedPids.Contains(processId))
                return BadgeCaptureStartResult.Degraded;

            if (_inFlight.Contains(key))
                return BadgeCaptureStartResult.AlreadyRunning;

            if (_retryAfterUtc.TryGetValue(key, out var retryAfter) && retryAfter > nowUtc)
                return BadgeCaptureStartResult.CoolingDown;

            if (_inFlight.Count >= MaxGlobalInFlight)
                return BadgeCaptureStartResult.ConcurrencyLimited;

            _retryAfterUtc.Remove(key);
            _inFlight.Add(key);
            return BadgeCaptureStartResult.Started;
        }
    }

    internal void Defer(IntPtr handle, int processId, DateTime retryAfterUtc)
    {
        var key = (handle, processId);
        lock (_sync)
        {
            if (!_retryAfterUtc.TryGetValue(key, out var current)
                || retryAfterUtc > current)
            {
                _retryAfterUtc[key] = retryAfterUtc;
            }
        }
    }

    internal bool RecordTimeout(int processId)
    {
        if (processId <= 0) return false;
        lock (_sync)
        {
            var next = _consecutiveTimeoutsByPid.TryGetValue(processId, out var current) ? current + 1 : 1;
            _consecutiveTimeoutsByPid[processId] = next;
            if (next >= ConsecutiveTimeoutsToDegrade)
            {
                return _degradedPids.Add(processId);
            }
            return false;
        }
    }

    internal void RecordHealthy(int processId)
    {
        if (processId <= 0) return;
        lock (_sync)
        {
            _consecutiveTimeoutsByPid.Remove(processId);
        }
    }

    internal void Complete(IntPtr handle, int processId)
    {
        lock (_sync)
        {
            _inFlight.Remove((handle, processId));
        }
    }
}
