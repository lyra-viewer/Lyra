using System.Collections.Concurrent;
using Lyra.Common;

namespace Lyra.Imaging.Loading;

internal sealed class PreloadTaskScheduler : TaskScheduler, IDisposable
{
    private readonly ConcurrentQueue<Task> _ahead = new();
    private readonly ConcurrentQueue<Task> _behind = new();
    private readonly SemaphoreSlim _available = new(0);

    /// <summary>Queued and not yet taken, by a worker or by <see cref="Promote"/>, with what runs it.</summary>
    private readonly ConcurrentDictionary<Task, Func<Task, bool>> _waiting = new();

    private readonly AheadLane _aheadLane;
    private readonly Func<Task, bool> _runBehind;
    private readonly List<Thread> _threads;
    private volatile bool _disposed;

    public PreloadTaskScheduler(int maxDegreeOfParallelism)
    {
        _aheadLane = new AheadLane(this);
        _runBehind = TryExecuteTask;
        _threads = new List<Thread>(maxDegreeOfParallelism);

        for (var i = 0; i < maxDegreeOfParallelism; i++)
        {
            var thread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = $"PreloadWorker-{i}",
                Priority = ThreadPriority.BelowNormal
            };

            _threads.Add(thread);
            thread.Start();
        }
    }

    /// <summary>Queues on the same workers, ahead of everything queued here directly.</summary>
    public TaskScheduler Ahead => _aheadLane;

    private void WorkerLoop()
    {
        while (true)
        {
            _available.Wait();

            if (_ahead.TryDequeue(out var task) || _behind.TryDequeue(out task))
            {
                if (_waiting.TryRemove(task, out var run))
                    run(task);

                continue;
            }

            if (_disposed)
                return;
        }
    }

    /// <summary>
    /// Runs a task still waiting here on the thread pool at once, ahead of the queue. False when
    /// it is not waiting here: already started, or never queued here.
    /// </summary>
    public bool Promote(Task? task)
    {
        if (task is null || !_waiting.TryRemove(task, out var run))
            return false;

        ThreadPool.UnsafeQueueUserWorkItem(static state => state.Run(state.Task), new Promotion(run, task), preferLocal: false);
        return true;
    }

    private sealed record Promotion(Func<Task, bool> Run, Task Task);

    protected override IEnumerable<Task> GetScheduledTasks() => _behind.Where(_waiting.ContainsKey).ToArray();

    protected override void QueueTask(Task task) => Enqueue(task, _behind, _runBehind);

    private void Enqueue(Task task, ConcurrentQueue<Task> lane, Func<Task, bool> run)
    {
        if (_disposed)
            throw new InvalidOperationException("The preload workers have shut down.");

        _waiting.TryAdd(task, run);
        lane.Enqueue(task);
        _available.Release();
    }

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

    private sealed class AheadLane : TaskScheduler
    {
        private readonly PreloadTaskScheduler _workers;
        private readonly Func<Task, bool> _run;

        public AheadLane(PreloadTaskScheduler workers)
        {
            _workers = workers;
            _run = TryExecuteTask;
        }

        protected override void QueueTask(Task task) => _workers.Enqueue(task, _workers._ahead, _run);

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => _workers._ahead.Where(_workers._waiting.ContainsKey).ToArray();
    }

    private static readonly TimeSpan ShutdownJoinTimeout = TimeSpan.FromSeconds(2);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _available.Release(_threads.Count);

        var allJoined = true;

        foreach (var thread in _threads)
        {
            if (thread.Join(ShutdownJoinTimeout))
                continue;

            allJoined = false;
            Logger.Warning($"[PreloadTaskScheduler] {thread.Name} did not finish within {ShutdownJoinTimeout.TotalSeconds}s; abandoning it so shutdown can proceed.");
        }

        if (allJoined)
            _available.Dispose();
    }
}