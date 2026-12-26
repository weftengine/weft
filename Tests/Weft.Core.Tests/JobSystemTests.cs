using System;
using System.Threading;
using System.Threading.Tasks;
using Weft.Core.Concurrency;
using Xunit;

namespace Weft.Core.Tests;

public class JobSystemTests
{
    [Fact]
    public void ParallelForVisitsEveryIndexOnce()
    {
        using var jobs = new JobSystem(4);
        var visits = new int[10_000];

        jobs.ParallelFor(visits.Length, 64, (start, end) =>
        {
            for (int i = start; i < end; i++)
            {
                Interlocked.Increment(ref visits[i]);
            }
        });

        Assert.All(visits, v => Assert.Equal(1, v));
    }

    [Fact]
    public void GroupWaitReturnsAfterAllJobs()
    {
        using var jobs = new JobSystem(2);
        using var group = new JobGroup();
        int done = 0;

        for (int i = 0; i < 100; i++)
        {
            jobs.Schedule(group, () =>
            {
                Thread.Sleep(1);
                Interlocked.Increment(ref done);
            });
        }

        group.Wait();

        Assert.Equal(100, done);
    }

    [Fact]
    public void WaitRethrowsAJobsException()
    {
        using var jobs = new JobSystem(2);
        using var group = new JobGroup();
        jobs.Schedule(group, () => throw new InvalidOperationException("boom"));

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(group.Wait);

        Assert.Equal("boom", error.Message);
    }

    [Fact]
    public void ParallelForNeverReturnsWhileABatchRuns()
    {
        using var jobs = new JobSystem(4);
        int ran = 0;
        for (int round = 0; round < 20_000; round++)
        {
            jobs.ParallelFor(12, 1, (_, _) =>
            {
                Interlocked.Increment(ref ran);
            });

            Assert.Equal(12, Interlocked.Exchange(ref ran, 0));
        }
    }

    [Fact]
    public async Task AJobMayWaitForJobsOfItsOwn()
    {
        using var jobs = new JobSystem(1);
        int done = 0;
        Task nested = Task.Run(() => jobs.ParallelFor(4, 1, (_, _) => jobs.ParallelFor(4, 1, (_, _) => Interlocked.Increment(ref done))), TestContext.Current.CancellationToken);

        await nested.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Equal(16, done);
    }

    [Fact]
    public async Task AJobMayAddToItsGroupWhileItIsWaitedFor()
    {
        using var jobs = new JobSystem(2);
        using var group = new JobGroup();
        int done = 0;
        void Split(int depth)
        {
            Interlocked.Increment(ref done);
            for (int i = 0; i < 2 && depth > 0; i++)
            {
                jobs.Schedule(group, () => Split(depth - 1));
            }
        }

        jobs.Schedule(group, () => Split(9));
        await Task.Run(group.Wait, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Equal(1023, done);
    }

    [Fact]
    public void AGroupIsReusableAfterAFailure()
    {
        using var jobs = new JobSystem(2);
        using var group = new JobGroup();
        jobs.Schedule(group, () => throw new InvalidOperationException("boom"));
        Assert.Throws<InvalidOperationException>(group.Wait);

        int done = 0;
        jobs.Schedule(group, () => done = 1);
        group.Wait();

        Assert.Equal(1, done);
    }

    [Fact]
    public async Task AJobThatADisposedSystemRefusesIsNotWaitedFor()
    {
        var jobs = new JobSystem(1);
        using var group = new JobGroup();
        jobs.Dispose();

        Assert.Throws<ObjectDisposedException>(() => jobs.Schedule(group, () => { }));

        await Task.Run(group.Wait, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void EmptyGroupDoesNotBlock()
    {
        using var group = new JobGroup();

        group.Wait();
    }
}
