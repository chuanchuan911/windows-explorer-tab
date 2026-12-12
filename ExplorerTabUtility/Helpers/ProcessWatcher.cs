using System;
using System.Linq;
using System.Threading;
using System.Diagnostics;
using System.Collections.Concurrent;

namespace ExplorerTabUtility.Helpers;

public class ProcessEventArgs(int processId, string processName, int sessionId) : EventArgs
{
    public int ProcessId { get; } = processId;
    public int SessionId { get; } = sessionId;
    public string ProcessName { get; } = processName;
    public DateTime Timestamp { get; } = DateTime.Now;
}

public enum SessionFilter
{
    All,
    Current
}

/// <summary>
/// Watches for process creation and termination events
/// </summary>
public class ProcessWatcher : IDisposable
{
    private readonly string _processName;
    private readonly TimeSpan _scanInterval;
    private readonly TimeSpan _fullScanInterval;
    private readonly Func<bool>? _fullScanProbe;
    private readonly SessionFilter _sessionFilter;
    private readonly int _currentSessionId;
    private readonly ConcurrentDictionary<int, (Process Process, int SessionId)> _trackedProcesses = new();
    private readonly Timer _scanTimer;
    private readonly object _scanLock = new();
    private readonly SynchronizationContext? _syncContext;
    private long _nextFullScanAt;
    private volatile bool _isMonitoring = true;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public event EventHandler<ProcessEventArgs>? ProcessCreated;
    public event EventHandler<ProcessEventArgs>? ProcessTerminated;

    /// <summary>
    /// Creates a new ProcessWatcher to monitor processes with the specified name
    /// </summary>
    /// <param name="processName">Name of the process to monitor (without .exe extension)</param>
    /// <param name="scanIntervalMs">How often to look for terminated processes in milliseconds</param>
    /// <param name="sessionFilter">Whether to monitor all sessions or only the current session</param>
    /// <param name="fullScanProbe">
    /// Optional cheap probe that returns true when the full process enumeration must run
    /// immediately (for example because the shell process was replaced). When it returns false,
    /// the expensive enumeration is only repeated once per <paramref name="fullScanIntervalMs"/>.
    /// </param>
    /// <param name="fullScanIntervalMs">
    /// Safety-net interval for the full process enumeration used to discover new processes.
    /// </param>
    public ProcessWatcher(string processName, int scanIntervalMs = 500, SessionFilter sessionFilter = SessionFilter.Current,
        Func<bool>? fullScanProbe = null, int fullScanIntervalMs = 5_000)
    {
        _processName = processName ?? throw new ArgumentNullException(nameof(processName));
        _scanInterval = TimeSpan.FromMilliseconds(Math.Max(100, scanIntervalMs)); // Minimum 100ms
        _fullScanInterval = TimeSpan.FromMilliseconds(Math.Max(scanIntervalMs, fullScanIntervalMs));
        _fullScanProbe = fullScanProbe;
        _sessionFilter = sessionFilter;
        using (var currentProcess = Process.GetCurrentProcess())
            _currentSessionId = currentProcess.SessionId;
        _syncContext = SynchronizationContext.Current;

        // Start scanning immediately, then at regular intervals
        _scanTimer = new Timer(ScanForProcesses, null, TimeSpan.Zero, _scanInterval);
    }

    /// <summary>
    /// Pauses the monitoring of processes
    /// </summary>
    public void Pause()
    {
        if (IsDisposed) return;
        _isMonitoring = false;
        _scanTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// Resumes the monitoring of processes
    /// </summary>
    public void Resume()
    {
        if (IsDisposed) return;
        _isMonitoring = true;

        // Re-scan everything on resume instead of waiting for the throttled interval.
        _nextFullScanAt = 0;
        _scanTimer.Change(TimeSpan.Zero, _scanInterval);
    }

    private void ScanForProcesses(object? state)
    {
        if (IsDisposed || !_isMonitoring) return;

        // Use lock to prevent concurrent scans
        if (!Monitor.TryEnter(_scanLock)) return;

        try
        {
            if (IsDisposed || !_isMonitoring) return;

            // Cheap part: one handle query per tracked process. This is what actually reports
            // terminations, and it is enough for the steady state.
            CheckTrackedProcesses();

            // Expensive part: enumerating every process in the session. It is only needed to
            // discover *new* processes, so it no longer runs on every tick.
            if (!ShouldRunFullScan()) return;

            DiscoverNewProcesses();
        }
        finally
        {
            Monitor.Exit(_scanLock);
        }
    }

    private void CheckTrackedProcesses()
    {
        // ConcurrentDictionary enumeration is thread safe and does not require a snapshot copy,
        // which previously allocated a List on every single tick.
        // Note: KeyValuePair.Deconstruct is not available on net481, hence the explicit members.
        foreach (var tracked in _trackedProcesses)
        {
            var pid = tracked.Key;
            var info = tracked.Value;

            bool hasExited;
            try
            {
                hasExited = info.Process.HasExited;
            }
            catch (Exception)
            {
                hasExited = true;
            }

            if (!hasExited || !_trackedProcesses.TryRemove(pid, out var removed)) continue;

            // The Process no longer exists, but we didn't get the exit event
            SafeCleanupAndNotifyTermination(pid, removed);
        }
    }

    /// <summary>
    /// Decides whether the full process enumeration is required. <see cref="Process.GetProcessesByName"/>
    /// snapshots every process on the machine, so running it twice per second for the whole
    /// lifetime of the application was the single largest recurring cost in the app.
    /// </summary>
    private bool ShouldRunFullScan()
    {
        var now = Stopwatch.GetTimestamp();

        if (_fullScanProbe?.Invoke() != true && now < _nextFullScanAt)
            return false;

        _nextFullScanAt = now + (long)(_fullScanInterval.TotalSeconds * Stopwatch.Frequency);
        return true;
    }

    private void DiscoverNewProcesses()
    {
        foreach (var process in Process.GetProcessesByName(_processName))
        {
            if (IsDisposed)
            {
                SafeDisposeProcess(process);
                continue;
            }

            try
            {
                var processId = process.Id;

                // Skip if already tracking
                if (_trackedProcesses.ContainsKey(processId))
                {
                    SafeDisposeProcess(process);
                    continue;
                }

                // Skip if session doesn't match filter
                if (_sessionFilter == SessionFilter.Current && process.SessionId != _currentSessionId)
                {
                    SafeDisposeProcess(process);
                    continue;
                }

                // Found a new process to track
                var sessionId = process.SessionId;
                process.Exited += OnProcessExited;
                process.EnableRaisingEvents = true;

                if (!_trackedProcesses.TryAdd(processId, (process, sessionId)))
                {
                    process.Exited -= OnProcessExited;
                    SafeDisposeProcess(process);
                    continue;
                }

                // Successfully added - raise ProcessCreated event
                var args = new ProcessEventArgs(processId, _processName, sessionId);
                RaiseEvent(ProcessCreated, args);
            }
            catch (Exception)
            {
                // Individual process handling failed
                SafeDisposeProcess(process);
            }
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (IsDisposed || !_isMonitoring) return;
        if (sender is not Process process) return;

        try
        {
            var processId = process.Id;

            // Remove from tracking dictionary
            if (_trackedProcesses.TryRemove(processId, out var info))
            {
                // Cleanup and notify
                SafeCleanupAndNotifyTermination(processId, info);
            }
        }
        catch (Exception)
        {
            // Process object might be in an inconsistent state after exit
        }
    }

    private void SafeCleanupAndNotifyTermination(int processId, (Process Process, int SessionId) info)
    {
        try
        {
            // Unhook event
            info.Process.Exited -= OnProcessExited;

            // Create event args
            var args = new ProcessEventArgs(processId, _processName, info.SessionId);

            // Raise event
            RaiseEvent(ProcessTerminated, args);
        }
        catch (Exception)
        {
            // Ignore cleanup errors
        }
        finally
        {
            // Always try to dispose
            SafeDisposeProcess(info.Process);
        }
    }

    private void RaiseEvent<T>(EventHandler<T>? eventHandler, T args) where T : EventArgs
    {
        if (eventHandler == null) return;

        // Raise event in the original synchronization context if available
        if (_syncContext != null)
        {
            _syncContext.Post(_ => eventHandler(this, args), null);
        }
        else
        {
            eventHandler(this, args);
        }
    }

    private void SafeDisposeProcess(Process process)
    {
        try
        {
            process.Dispose();
        }
        catch (Exception)
        {
            // Ignore disposal errors
        }
    }

    /// <summary>
    /// Releases all resources used by the ProcessWatcher
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _isMonitoring = false;

        // Stop timer
        try
        {
            _scanTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _scanTimer.Dispose();
        }
        catch
        {
            // ignored
        }

        // Wait for any in-flight scan to finish before tearing down tracked Process handles.
        lock (_scanLock)
        {
            foreach (var kvp in _trackedProcesses)
            {
                try
                {
                    kvp.Value.Process.Exited -= OnProcessExited;
                }
                catch
                {
                    // ignored
                }

                SafeDisposeProcess(kvp.Value.Process);
            }

            _trackedProcesses.Clear();
        }
    }
}