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
/// is still running or during cooldown, enforces a global concurrency cap, force-releases
/// timed-out/abandoned slots so hung workers cannot permanently freeze scanning, and
/// tracks recoverable per-process-instance degradation keyed by (PID, StartUtcTicks) (T7 / R2).
/// </summary>
internal sealed class BadgeCaptureGate
{
    internal const int MaxGlobalInFlight = 4;
    internal const int ConsecutiveTimeoutsToDegrade = 3;
    private const int MaxTrackedProcesses = 64;

    private readonly object _sync = new();
    private readonly Dictionary<(IntPtr Handle, int ProcessId), long> _inFlight = [];
    private readonly Dictionary<(IntPtr Handle, int ProcessId), DateTime> _retryAfterUtc = [];
    private readonly Dictionary<(int ProcessId, long StartTicks), int> _consecutiveTimeouts = [];
    private readonly HashSet<(int ProcessId, long StartTicks)> _degradedProcesses = [];
    private readonly List<(IntPtr Handle, int ProcessId)> _expiredScratch = [];
    private long _nextCaptureId;
    private int _consecutiveConcurrencyLimits;

    internal int ActiveInFlightCount
    {
        get { lock (_sync) return _inFlight.Count; }
    }

    internal int ConsecutiveConcurrencyLimits
    {
        get { lock (_sync) return _consecutiveConcurrencyLimits; }
    }

    internal bool IsProcessDegraded(int processId, long processStartUtcTicks = 0)
    {
        lock (_sync) return _degradedProcesses.Contains((processId, processStartUtcTicks));
    }

    internal BadgeCaptureStartResult TryBegin(IntPtr handle, int processId, DateTime nowUtc)
        => TryBegin(handle, processId, 0, nowUtc, out _);

    internal BadgeCaptureStartResult TryBegin(
        IntPtr handle,
        int processId,
        long processStartUtcTicks,
        DateTime nowUtc,
        out long captureId)
    {
        captureId = 0;
        var key = (handle, processId);
        var procKey = (processId, processStartUtcTicks);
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

            if (processId > 0 && _degradedProcesses.Contains(procKey))
                return BadgeCaptureStartResult.Degraded;

            if (_inFlight.ContainsKey(key))
                return BadgeCaptureStartResult.AlreadyRunning;

            if (_retryAfterUtc.TryGetValue(key, out var retryAfter) && retryAfter > nowUtc)
                return BadgeCaptureStartResult.CoolingDown;

            if (_inFlight.Count >= MaxGlobalInFlight)
            {
                _consecutiveConcurrencyLimits++;
                return BadgeCaptureStartResult.ConcurrencyLimited;
            }

            _consecutiveConcurrencyLimits = 0;
            _retryAfterUtc.Remove(key);
            captureId = ++_nextCaptureId;
            _inFlight[key] = captureId;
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

    /// <summary>
    /// Force-releases a timed-out in-flight slot (abandoned worker) and records a timeout
    /// against the process instance. Late completion of the abandoned captureId is ignored (R2).
    /// </summary>
    internal bool AbandonAndRecordTimeout(
        IntPtr handle,
        int processId,
        long processStartUtcTicks,
        long captureId)
    {
        var key = (handle, processId);
        var procKey = (processId, processStartUtcTicks);
        lock (_sync)
        {
            if (_inFlight.TryGetValue(key, out var activeId) && activeId == captureId)
            {
                _inFlight.Remove(key);
            }
            if (processId <= 0) return false;
            PruneProcessMapsIfNeededLocked();
            var next = _consecutiveTimeouts.TryGetValue(procKey, out var current) ? current + 1 : 1;
            _consecutiveTimeouts[procKey] = next;
            if (next >= ConsecutiveTimeoutsToDegrade)
            {
                return _degradedProcesses.Add(procKey);
            }
            return false;
        }
    }

    internal void RecordHealthy(int processId, long processStartUtcTicks = 0)
    {
        if (processId <= 0) return;
        var procKey = (processId, processStartUtcTicks);
        lock (_sync)
        {
            _consecutiveTimeouts.Remove(procKey);
            _degradedProcesses.Remove(procKey);
        }
    }

    internal void Complete(IntPtr handle, int processId)
    {
        lock (_sync)
        {
            _inFlight.Remove((handle, processId));
        }
    }

    internal void Complete(IntPtr handle, int processId, long captureId)
    {
        var key = (handle, processId);
        lock (_sync)
        {
            if (_inFlight.TryGetValue(key, out var activeId) && activeId == captureId)
            {
                _inFlight.Remove(key);
            }
        }
    }

    private void PruneProcessMapsIfNeededLocked()
    {
        if (_consecutiveTimeouts.Count > MaxTrackedProcesses)
        {
            _consecutiveTimeouts.Clear();
        }
        if (_degradedProcesses.Count > MaxTrackedProcesses)
        {
            _degradedProcesses.Clear();
        }
    }
}
