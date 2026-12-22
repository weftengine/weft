using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace Weft.Rendering;

/// <summary>
/// The threads that read the mip levels of streamed textures for the <see cref="TextureStreamer"/> (<see cref="ITextureSource.ReadLevel"/>), first asked first read, and the levels they have read, which the render
/// thread takes (<see cref="TryTake"/>). A level that does not read comes back with its error.
/// </summary>
internal sealed class TextureLevelReader : IDisposable
{
    private readonly Queue<(StreamedTexture Texture, int Level)> _jobs = new();
    private readonly ConcurrentQueue<Read> _done = new();
    private readonly object _lock = new();
    private readonly Thread[] _workers;
    private int _pending;
    private bool _stopping;

    /// <summary>A level that was read: its texels, or why they could not be.</summary>
    public readonly record struct Read(StreamedTexture Texture, int Level, ReadOnlyMemory<byte> Data, Exception? Error);

    /// <param name="workerCount">How many threads read levels.</param>
    public TextureLevelReader(int workerCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCount, 1);
        _workers = new Thread[workerCount];
        for (int i = 0; i < _workers.Length; i++)
        {
            _workers[i] = new Thread(Work) { IsBackground = true, Name = $"Texture streaming {i}" };
            _workers[i].Start();
        }
    }

    /// <summary>How many levels are asked for and not read yet.</summary>
    public int Pending
    {
        get
        {
            lock (_lock)
            {
                return _pending;
            }
        }
    }

    /// <summary>Asks for level <paramref name="level"/> of <paramref name="texture"/> to be read from its source.</summary>
    public void Enqueue(StreamedTexture texture, int level)
    {
        lock (_lock)
        {
            _jobs.Enqueue((texture, level));
            _pending++;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>Takes a level that was read, when there is one.</summary>
    public bool TryTake(out Read read) => _done.TryDequeue(out read);

    /// <summary>Waits until every level that was asked for has been read. False when that took longer than <paramref name="timeout"/>.</summary>
    public bool WaitForIdle(TimeSpan timeout)
    {
        DateTime end = DateTime.UtcNow + timeout;
        lock (_lock)
        {
            while (_pending > 0)
            {
                TimeSpan left = end - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !Monitor.Wait(_lock, left))
                {
                    return _pending == 0;
                }
            }
        }

        return true;
    }

    private void Work()
    {
        while (true)
        {
            (StreamedTexture Texture, int Level) job;
            lock (_lock)
            {
                while (_jobs.Count == 0)
                {
                    if (_stopping)
                    {
                        return;
                    }

                    Monitor.Wait(_lock);
                }

                job = _jobs.Dequeue();
            }

            ReadOnlyMemory<byte> data = default;
            Exception? error = null;
            try
            {
                data = job.Texture.Source.ReadLevel(job.Level);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                error = exception;
            }

            _done.Enqueue(new Read(job.Texture, job.Level, data, error));
            lock (_lock)
            {
                _pending--;
                Monitor.PulseAll(_lock);
            }
        }
    }

    /// <summary>Drops the levels not started yet and waits for the threads to finish the ones they are reading.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _stopping = true;
            _jobs.Clear();
            Monitor.PulseAll(_lock);
        }

        foreach (Thread worker in _workers)
        {
            worker.Join();
        }
    }
}
