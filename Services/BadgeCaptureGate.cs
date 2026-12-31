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
    internal static readonly TimeSpan DefaultDegradedProbeInterval = TimeSpan.FromMinutes(5);
    private const int MaxTrackedProcesses = 64;

    private readonly object _sync = new();
    private readonly TimeSpan _degradedProbeInterval;
    private readonly Dictionary<(IntPtr Handle, int ProcessId), long> _inFlight = [];
    private readonly Dictionary<(IntPtr Handle, int ProcessId), DateTime> _retryAfterUtc = [];
    private readonly Dictionary<(int ProcessId, long StartTicks), int> _consecutiveTimeouts = [];
    private readonly Dictionary<(int ProcessId, long StartTicks), DateTime> _degradedProbeAfterUtc = [];
    private readonly Queue<(int ProcessId, long StartTicks)> _trackedProcessOrder = new();
    private readonly List<(IntPtr Handle, int ProcessId)> _expiredScratch = [];
    private long _nextCaptureId;
    private int _consecutiveConcurrencyLimits;

    internal BadgeCaptureGate(TimeSpan? degradedProbeInterval = null)
    {
        _degradedProbeInterval = degradedProbeInterval ?? DefaultDegradedProbeInterval;
    }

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
        lock (_sync) return _degradedProbeAfterUtc.ContainsKey((processId, processStartUtcTicks));
    }

    internal int DegradedProcessCount
    {
        get { lock (_sync) return _degradedProbeAfterUtc.Count; }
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

            var isDegradedProbe = false;
            if (processId > 0 && _degradedProbeAfterUtc.TryGetValue(procKey, out var probeAfterUtc))
            {
                if (nowUtc < probeAfterUtc)
                    return BadgeCaptureStartResult.Degraded;
                isDegradedProbe = true;
            }

            if (_inFlight.ContainsKey(key))
                return BadgeCaptureStartResult.AlreadyRunning;

            if (_retryAfterUtc.TryGetValue(key, out var retryAfter) && retryAfter > nowUtc)
                return BadgeCaptureStartResult.CoolingDown;

            if (_inFlight.Count >= MaxGlobalInFlight)
            {
                _consecutiveConcurrencyLimits++;
                return BadgeCaptureStartResult.ConcurrencyLimited;
            }

            if (isDegradedProbe)
            {
                // Advance the next probe gate so only one low-frequency recovery probe runs per interval (S1).
                _degradedProbeAfterUtc[procKey] = nowUtc + _degradedProbeInterval;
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
    /// against the process instance. Late completion of the abandoned captureId is ignored (R2 / S1).
    /// </summary>
    internal bool AbandonAndRecordTimeout(
        IntPtr handle,
        int processId,
        long processStartUtcTicks,
        long captureId,
        DateTime? nowUtc = null)
    {
        var key = (handle, processId);
        var procKey = (processId, processStartUtcTicks);
        var stamp = nowUtc ?? DateTime.UtcNow;
        lock (_sync)
        {
            if (_inFlight.TryGetValue(key, out var activeId) && activeId == captureId)
            {
                _inFlight.Remove(key);
            }
            if (processId <= 0) return false;
            var isNewEntry = !_consecutiveTimeouts.ContainsKey(procKey) && !_degradedProbeAfterUtc.ContainsKey(procKey);
            PruneProcessMapsIfNeededLocked();
            if (isNewEntry) _trackedProcessOrder.Enqueue(procKey);
            var next = _consecutiveTimeouts.TryGetValue(procKey, out var current) ? current + 1 : 1;
            _consecutiveTimeouts[procKey] = next;
            if (next >= ConsecutiveTimeoutsToDegrade)
            {
                var wasDegraded = _degradedProbeAfterUtc.ContainsKey(procKey);
                _degradedProbeAfterUtc[procKey] = stamp + _degradedProbeInterval;
                return !wasDegraded;
            }
            return false;
        }
    }

    internal void ResetDegradedProbeTimer(int processId, long processStartUtcTicks, DateTime nowUtc)
    {
        if (processId <= 0) return;
        var procKey = (processId, processStartUtcTicks);
        lock (_sync)
        {
            if (_degradedProbeAfterUtc.ContainsKey(procKey))
            {
                _degradedProbeAfterUtc[procKey] = nowUtc + _degradedProbeInterval;
            }
        }
    }

    internal void RecordHealthy(int processId, long processStartUtcTicks = 0)
    {
        if (processId <= 0) return;
        var procKey = (processId, processStartUtcTicks);
        lock (_sync)
        {
            _consecutiveTimeouts.Remove(procKey);
            _degradedProbeAfterUtc.Remove(procKey);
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
        while ((_consecutiveTimeouts.Count >= MaxTrackedProcesses || _degradedProbeAfterUtc.Count >= MaxTrackedProcesses)
            && _trackedProcessOrder.Count > 0)
        {
            var oldest = _trackedProcessOrder.Dequeue();
            _consecutiveTimeouts.Remove(oldest);
            _degradedProbeAfterUtc.Remove(oldest);
        }
    }
}
