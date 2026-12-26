using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using Weft.Core.Diagnostics;

namespace Weft.Core.Concurrency;

/// <summary>The jobs scheduled together on a <see cref="JobSystem"/>; <see cref="Wait"/> returns when all of them have run. It can be used again after that.</summary>
public sealed class JobGroup : IDisposable
{
    private readonly object _lock = new(); // for all the fields; signalled when a job is added and when the last one ends
    private readonly Queue<Action> _queued = [];
    private int _running;
    private Exception? _failure;

    internal void Add(Action job)
    {
        lock (_lock)
        {
            _queued.Enqueue(job);
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>Runs the next job on this thread; false when all of them have been taken.</summary>
    internal bool RunNext()
    {
        Action? job;
        lock (_lock)
        {
            if (!_queued.TryDequeue(out job))
            {
                return false;
            }

            _running++;
        }

        Exception? failure = null;
        try
        {
            using ProfilerZone zone = Profiler.Zone("Job");
            job();
        }
        catch (Exception e)
        {
            failure = e;
        }

        lock (_lock)
        {
            _failure ??= failure;
            if (--_running == 0)
            {
                Monitor.PulseAll(_lock);
            }
        }

        return true;
    }

    /// <summary>Runs the jobs that no worker has taken yet, blocks until the others have run, then rethrows the first exception a job threw. A job may wait for a group of its own, not for the one it is in.</summary>
    public void Wait()
    {
        Exception? failure = Finish();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    /// <summary>Waits for the jobs that have not run, so that none outlives what it works on. An exception that <see cref="Wait"/> did not rethrow is dropped.</summary>
    public void Dispose() => Finish();

    private Exception? Finish()
    {
        while (true)
        {
            while (RunNext())
            {
            }

            lock (_lock)
            {
                while (_running > 0 && _queued.Count == 0)
                {
                    Monitor.Wait(_lock);
                }

                if (_queued.Count == 0)
                {
                    Exception? failure = _failure;
                    _failure = null;
                    return failure;
                }
            }
        }
    }
}
