using System.Collections.Concurrent;

namespace Madelene.Indexing;

/// <summary>
/// A task scheduler with its own threads. Segment builds (seals and merges) run their <c>Parallel.For</c> loops
/// here instead of on the shared thread pool: a merge of a 10M-row bucket keeps every pool thread busy for minutes,
/// and searches (which also fan out on the pool) and the host's async continuations then queue behind it.
/// </summary>
internal sealed class DedicatedScheduler : TaskScheduler, IDisposable
{
    [ThreadStatic]
    private static DedicatedScheduler? t_owner;

    private readonly BlockingCollection<Task> _queue = new();
    private readonly Thread[] _threads;

    public DedicatedScheduler(string name, int threads, ThreadPriority priority)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        _threads = new Thread[threads];
        for (var i = 0; i < threads; i++)
        {
            _threads[i] = new Thread(Run) { IsBackground = true, Name = $"{name}-{i}", Priority = priority };
            _threads[i].Start();
        }
    }

    public override int MaximumConcurrencyLevel => _threads.Length;

    /// <summary>Options that run a <c>Parallel</c> loop on this scheduler's threads only.</summary>
    public ParallelOptions ParallelOptions => new() { TaskScheduler = this, MaxDegreeOfParallelism = _threads.Length };

    /// <summary>Default for builds that don't go through an index (tests, tools): the shared pool.</summary>
    public static ParallelOptions SharedPool { get; } = new();

    protected override void QueueTask(Task task) => _queue.Add(task);

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
        ReferenceEquals(t_owner, this) && TryExecuteTask(task);

    protected override IEnumerable<Task> GetScheduledTasks() => _queue.ToArray();

    public void Dispose() => _queue.CompleteAdding();

    private void Run()
    {
        t_owner = this;
        // Not GetConsumingEnumerable: its enumerator keeps the last item in Current while it waits for the next
        // one. A Parallel.For task references the loop body and everything the body captured (a merge's rows,
        // ~1 KB each), so idle threads kept the last 10M-row merge (~11 GB) alive until the next build ran.
        while (true)
        {
            Task? task = null;
            if (!_queue.TryTake(out task, Timeout.Infinite))
                return; // disposed
            TryExecuteTask(task);
            task = null;
        }
    }
}
