using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace ExplorerTabUtility.Helpers;

public sealed class StaTaskScheduler : TaskScheduler, IDisposable
{
    private readonly Thread _staThread;
    private readonly BlockingCollection<Task> _tasks = new();
    private int _disposed;

    public StaTaskScheduler()
    {
        _staThread = new Thread(Run)
        {
            IsBackground = true,
            Name = "STA Thread"
        };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();
    }

    private void Run()
    {
        try
        {
            foreach (var task in _tasks.GetConsumingEnumerable())
            {
                try
                {
                    TryExecuteTask(task);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Exception in STA thread: {ex}");
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Collection was disposed during shutdown.
        }
        catch (InvalidOperationException)
        {
            // Adding was completed concurrently while waking up.
        }
    }

    // Called by the TPL to queue a task
    protected override void QueueTask(Task task)
    {
        _tasks.Add(task);
    }

    // (Optional) TPL calls this to see if we can run inline
    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued)
    {
        // Since this scheduler only wants tasks on its dedicated thread, we *generally*
        // disallow inlining unless this is the STA thread itself.
        if (Thread.CurrentThread == _staThread)
        {
            return TryExecuteTask(task);
        }
        return false;
    }

    protected override IEnumerable<Task> GetScheduledTasks()
    {
        return _tasks.ToArray();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try
        {
            _tasks.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        // The STA thread can be blocked inside a shell COM call. Joining without a timeout made
        // shutdown hang indefinitely behind it. Only dispose the collection if the thread actually
        // stopped; otherwise leave it for GC so the abandoned background thread cannot throw an
        // unhandled ObjectDisposedException when its COM call eventually returns.
        if (_staThread.Join(TimeSpan.FromSeconds(2)))
        {
            _tasks.Dispose();
        }
        else
        {
            Debug.WriteLine("STA thread did not stop in time; abandoning it.");
        }
    }
}