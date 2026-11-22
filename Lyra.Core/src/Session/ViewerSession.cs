using Lyra.Common;
using Lyra.FileLoader.Duplicates;
using Lyra.FileLoader.Enumeration;
using Lyra.FileLoader.Navigation;
using Lyra.FileLoader.Store;
using Lyra.GUI;
using Lyra.Imaging;
using Lyra.Imaging.Content;

namespace Lyra.Session;

/// <summary>
/// The collection, the view mode and which image is open, without SDL. Owns the order in which
/// an image is opened and the rest let go. Main thread only.
/// </summary>
internal sealed class ViewerSession(IImageCache images, Func<string, bool>? fileExists = null)
{
    internal const int PreloadDepth = 3;
    internal const int CleanupSafeRange = 4;

    private readonly Func<string, bool> _fileExists = fileExists ?? File.Exists;

    private HashSet<WarmTarget>? _toWarm;

    public DirectoryNavigator Navigator { get; } = new();

    /// <summary>The only place the mode is written.</summary>
    public ViewMode ViewMode { get; private set; } = ViewMode.Default;

    /// <summary>
    /// Opens the image at the cursor, after dropping records whose files are gone. The new image
    /// becomes current before the rest is let go, so the outgoing one is released with them.
    /// Null when the collection is empty.
    /// </summary>
    public Composite? OpenCurrent(NavigationDirection direction = NavigationDirection.None)
    {
        PurgeMissing(direction);
        if (ReconcileViewMode())
            PurgeMissing(direction);

        var path = Navigator.GetCurrent();
        if (path is null)
        {
            images.Close();
            images.Cleanup([]);
            return null;
        }

        var composite = images.Open(path);
        images.Cleanup(Navigator.GetRange(CleanupSafeRange));
        images.Preload(Navigator.GetRange(PreloadDepth));

        if (_toWarm is { } toWarm)
        {
            _toWarm = null;
            images.Prewarm(toWarm);
        }

        return composite;
    }

    private void PurgeMissing(NavigationDirection direction)
    {
        while (Navigator.GetCurrent() is { } candidate && !images.IsLoading(candidate) && !_fileExists(candidate))
        {
            Navigator.Purge(candidate);
            images.Purge(candidate);

            if (direction == NavigationDirection.Backward && Navigator.HasPrevious())
                Navigator.MoveToPrevious();
        }
    }

    public void ApplyCollection(CollectionLoadResult result)
    {
        var toWarm = WarmTargetsIn(result.Files);

        Navigator.ApplyCollection(result);
        ViewMode = ViewMode.Default;

        _toWarm = toWarm.Count > 0 ? toWarm : null;
    }

    internal static HashSet<WarmTarget> WarmTargetsIn(IReadOnlyList<FileRecord> files)
    {
        var targets = new HashSet<WarmTarget>();
        var byExtension = new Dictionary<string, WarmTarget?>(StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();

        foreach (var file in files)
        {
            WarmTarget? target;

            if (file.Detected != ImageFormatType.Unknown)
                target = WarmTargets.For(file.Detected, file.Path);
            else
            {
                var extension = Path.GetExtension(file.Path.AsSpan());
                if (!byExtension.TryGetValue(extension, out target))
                {
                    var key = extension.ToString();
                    target = WarmTargets.For(ImageFormat.GetImageFormat(key), key);
                    byExtension[key] = target;
                }
            }

            if (target is { } found)
                targets.Add(found);
        }

        return targets;
    }

    public bool TryEnterDuplicatesView()
    {
        if (ViewMode != ViewMode.Default || !Navigator.ApplyDuplicatesSubset())
            return false;

        ViewMode = ViewMode.Duplicates;
        return true;
    }

    public bool TryLeaveViewMode()
    {
        if (ViewMode != ViewMode.Duplicates)
            return false;

        Navigator.RestoreFullCollection();
        ViewMode = ViewMode.Default;
        return true;
    }
    
    public bool ApplyScan(DuplicateScanResult result, bool finished)
    {
        var store = Navigator.Store;
        if (result.Generation != store.Generation)
        {
            Logger.Info("[ViewerSession] The collection changed during the scan; its result was dropped.");
            return false;
        }

        store.ApplyScan(result.Records, groups: finished);
        return finished;
    }
    
    private bool ReconcileViewMode()
    {
        var hasSubset = Navigator.HasDuplicatesSubset;

        switch (ViewMode)
        {
            case ViewMode.Duplicates when !hasSubset:
                Logger.Warning("[ViewerSession] Duplicates mode without a duplicates subset; resetting to default.");
                ViewMode = ViewMode.Default;
                return false;

            case ViewMode.Duplicates when Navigator.GetCurrent() is null:
                Logger.Info("[ViewerSession] No duplicates left; restoring the full collection.");
                Navigator.RestoreFullCollection();
                ViewMode = ViewMode.Default;
                return true;

            case not ViewMode.Duplicates when hasSubset:
                Logger.Warning($"[ViewerSession] Duplicates subset applied in {ViewMode} mode; restoring the full collection.");
                Navigator.RestoreFullCollection();
                return true;

            default:
                return false;
        }
    }
}
