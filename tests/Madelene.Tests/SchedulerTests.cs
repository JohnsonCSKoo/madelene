using System.Runtime.CompilerServices;
using Madelene.Indexing;
using Xunit;

namespace Madelene.Tests;

public sealed class SchedulerTests
{
    /// <summary>
    /// Idle scheduler threads must not keep the last parallel loop's captured state alive. They did when the
    /// threads consumed the queue with GetConsumingEnumerable (the enumerator holds the last task), which kept a
    /// whole merge's rows in memory after the merge finished.
    /// </summary>
    [Fact]
    public void IdleThreadsReleaseTheLastLoop()
    {
        using var scheduler = new DedicatedScheduler("test", 4, ThreadPriority.Normal);
        var weak = RunLoopCapturing(scheduler);
        Thread.Sleep(200); // let the workers go back to waiting

        for (var i = 0; i < 5 && weak.IsAlive; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }

        Assert.False(weak.IsAlive, "a scheduler thread still references the finished loop's state");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunLoopCapturing(DedicatedScheduler scheduler)
    {
        var payload = new byte[16 << 20];
        Parallel.For(0, 64, scheduler.ParallelOptions, i => payload[i] = 1);
        return new WeakReference(payload);
    }
}
