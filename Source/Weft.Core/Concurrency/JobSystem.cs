using System;
using System.Collections.Concurrent;
using System.Threading;
using Weft.Core.Diagnostics;

namespace Weft.Core.Concurrency;

/// <summary>A fixed pool of worker threads that runs jobs in the order they were scheduled.</summary>
public sealed class JobSystem : IDisposable
{
    private readonly BlockingCollection<JobGroup> _queue = []; // one entry for each job: the group whose next one is to be run
    private readonly Thread[] _workers;
    private bool _disposed;

    /// <param name="workerCount">Number of threads; by default one fewer than the logical processors (the thread that waits for the jobs runs them too).</param>
    public JobSystem(int workerCount = 0)
    {
        if (workerCount <= 0)
        {
            workerCount = Math.Max(1, Environment.ProcessorCount - 1);
        }

        _workers = new Thread[workerCount];
        for (int i = 0; i < workerCount; i++)
        {
            _workers[i] = new Thread(Work) { Name = $"Weft job worker {i}", IsBackground = true };
            _workers[i].Start();
        }
    }

    public int WorkerCount => _workers.Length;

    /// <summary>Queues a job, for a worker or for the thread that waits for <paramref name="group"/>, whichever is free first.</summary>
    public void Schedule(JobGroup group, Action job)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        group.Add(job);
        _queue.Add(group);
    }

    /// <summary>Runs <paramref name="body"/> over [0, <paramref name="count"/>) in batches, and returns when all of it has run.</summary>
    /// <param name="body">Receives the start (inclusive) and end (exclusive) of one batch.</param>
    public void ParallelFor(int count, int batchSize, Action<int, int> body)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        using var group = new JobGroup();
        for (int start = 0; start < count;)
        {
            int begin = start;
            int end = begin + Math.Min(batchSize, count - begin);
            Schedule(group, () => body(begin, end));
            start = end;
        }

        group.Wait();
    }

    private void Work()
    {
        Profiler.ThreadName(Thread.CurrentThread.Name ?? "Weft job worker");
        foreach (JobGroup group in _queue.GetConsumingEnumerable())
        {
            group.RunNext(); // none is left when the thread that waits took it
        }
    }

    /// <summary>Runs what is queued and ends the workers.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queue.CompleteAdding();
        foreach (Thread worker in _workers)
        {
            worker.Join();
        }

        _queue.Dispose();
    }
}
