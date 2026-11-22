using Lyra.Common;
using Lyra.Common.SystemExtensions;
using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Status;

namespace Lyra.Imaging.Loading;

internal sealed partial class ImageLoader
{
    private void RemoveWhere(Func<string, bool> predicate, string reason)
    {
        foreach (var key in _jobs.Keys)
        {
            if (predicate(key))
                Remove(key, reason);
        }
    }

    private void Remove(string path, string reason)
    {
        if (_jobs.TryRemove(path, out var lazy) && lazy.IsValueCreated)
        {
            RememberSize(path, lazy.Value.Composite);
            Retire(lazy.Value, path, reason);
        }
    }

    private bool RemoveExactly(string path, Lazy<ImageJob> lazy, string reason)
    {
        if (!_jobs.TryRemove(KeyValuePair.Create(path, lazy)))
            return false;

        RememberSize(path, lazy.Value.Composite);
        Retire(lazy.Value, path, reason);
        return true;
    }

    private void RememberSize(string path, Composite composite)
    {
        if (SafeByteSize(composite) is > 0 and var bytes)
            _decodedBytes[path] = bytes;
    }

    private void Retire(ImageJob job, string key, string reason)
    {
        job.Cancellation.CancelSilently();

        WhenDone(job.Task, () =>
        {
            var background = job.Composite.BackgroundDecodeTask;
            if (!background.IsCompleted)
                Logger.Debug(typeof(ImageLoader), $"{reason}: waiting for background decode before dispose: {key}");

            WhenDone(background, () => Discard(job, key, reason));
        });
    }

    private void Discard(ImageJob job, string key, string reason)
    {
        LogTerminalState(job, key, reason);
        _onScreen.DisposeWhenHidden(job.Composite);
        job.Cancellation.CancelAndDisposeSilently();
    }

    private static void WhenDone(Task task, Action continuation)
    {
        if (task.IsCompleted)
        {
            continuation();
            return;
        }

        task.ContinueWith(_ => continuation(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static void LogTerminalState(ImageJob job, string key, string reason)
    {
        var state = job.Composite.State;

        if (state == CompositeState.Cancelled)
            Logger.Debug(typeof(ImageLoader), $"{reason}: cancelled decode: {key}");
        else if (job.Task.IsFaulted)
            Logger.Warning(typeof(ImageLoader), $"{reason}: failed decode: {key}: {job.Task.Exception}");
        else if (state != CompositeState.Complete)
            Logger.Warning(typeof(ImageLoader), $"{reason}: not complete: {key} (state={state}).");
    }
}