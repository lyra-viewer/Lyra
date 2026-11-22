using Lyra.Common;
using Lyra.PathUtils;

namespace Lyra.FileLoader.Store;

/// <summary>
/// In-memory store for the current collection of <see cref="FileRecord"/>s plus a
/// single cursor. It only stores, sorts, and remembers position (prev/next/seek);
/// </summary>
public sealed class FileRecordDatabase
{
    private List<FileRecord> _records = [];

    private readonly Dictionary<string, int> _indexByPath = new(PathComparer.CommonPathComparer);

    private int _index = -1;

    // Duplicates view: when active, _records holds only the grouped subset and the full
    // collection is stashed here for restoration on exit.
    private List<FileRecord>? _stashedRecords;
    private int _stashedIndex;

    public bool InDuplicatesView => _stashedRecords is not null;

    public IReadOnlyList<FileRecord> Records => _records;
    public int Count => _records.Count;
    public int CurrentIndex => _index;
    public FileRecord? Current => (uint)_index < (uint)_records.Count ? _records[_index] : null;

    public void Load(IEnumerable<FileRecord> records, IComparer<FileRecord>? comparer = null, string? currentPath = null)
    {
        _stashedRecords = null;
        Generation++;

        _records = records as List<FileRecord> ?? [.. records];

        if (comparer != null)
            _records.Sort(comparer);

        RebuildIndexMap();

        _index = currentPath != null && _indexByPath.TryGetValue(currentPath, out var i) ? i : (_records.Count > 0 ? 0 : -1);
    }

    /// <summary>Changes whenever <see cref="Load"/> replaces the collection, so work begun on an earlier one can tell.</summary>
    public int Generation { get; private set; }

    /// <summary>
    /// Takes in what a duplicate scan learned about the records it was handed: sizes and hashes always,
    /// and with <paramref name="groups"/> the group ids too, replacing every earlier grouping.
    /// Records that are no longer here are skipped. Not valid while in the duplicates view.
    /// </summary>
    public void ApplyScan(IReadOnlyList<FileRecord> scanned, bool groups)
    {
        if (InDuplicatesView)
        {
            Logger.Warning("[FileRecordDatabase] A scan result arrived in the duplicates view; it was not applied.");
            return;
        }

        if (groups)
            ClearGroups();

        foreach (var learned in scanned)
        {
            if (!_indexByPath.TryGetValue(learned.Path, out var i))
                continue;

            var record = _records[i];
            _records[i] = record with
            {
                Size = learned.HasSize ? learned.Size : record.Size,
                ContentHash = learned.HasContentHash ? learned.ContentHash : record.ContentHash,
                PHash = learned.HasPHash ? learned.PHash : record.PHash,
                GroupId = groups ? learned.GroupId : record.GroupId
            };
        }
    }

    private void ClearGroups()
    {
        for (var i = 0; i < _records.Count; i++)
        {
            if (_records[i].GroupId.HasValue)
                _records[i] = _records[i] with { GroupId = null };
        }
    }

    /// <summary>
    /// Switches to a view of only the grouped records (sorted by group id), stashing the full
    /// collection. Returns false (and stays unchanged) if nothing is grouped. Idempotent.
    /// </summary>
    public bool EnterDuplicatesView()
    {
        if (InDuplicatesView)
            return true;

        var subset = _records
            .Where(r => r.HasGroup)
            .OrderBy(r => r.GroupId!.Value)
            .ThenBy(r => r.Name, NaturalStringComparer.Instance)
            .ToList();

        if (subset.Count == 0)
            return false;

        _stashedRecords = _records;
        _stashedIndex = _index;

        _records = subset;
        RebuildIndexMap();
        _index = 0;
        return true;
    }

    /// <summary>
    /// Restores the full stashed collection at the record shown in the subset; falls back to
    /// the pre-scan position when the subset has no current record.
    /// </summary>
    public void ExitDuplicatesView()
    {
        if (_stashedRecords is null)
            return;

        var currentPath = Current?.Path;

        _records = _stashedRecords;
        _stashedRecords = null;
        RebuildIndexMap();

        if (currentPath != null && _indexByPath.TryGetValue(currentPath, out var i))
            _index = i;
        else
            _index = _records.Count == 0 ? -1 : Math.Clamp(_stashedIndex, 0, _records.Count - 1);
    }

    public void MoveNext()
    {
        if (_index >= 0 && _index < _records.Count - 1)
            _index++;
    }

    public void MovePrevious()
    {
        if (_index > 0)
            _index--;
    }

    public void MoveToFirst()
    {
        if (_records.Count > 0)
            _index = 0;
    }

    public void MoveToLast()
    {
        if (_records.Count > 0)
            _index = _records.Count - 1;
    }

    /// <summary>Sets the cursor to an explicit index, clamped to the valid range.</summary>
    public void MoveToIndex(int index)
    {
        if (_records.Count == 0)
            return;

        _index = Math.Clamp(index, 0, _records.Count - 1);
    }

    /// <summary>Seeks the cursor to a record by path. Returns false if not found.</summary>
    public bool MoveTo(string path)
    {
        if (!_indexByPath.TryGetValue(path, out var i))
            return false;

        _index = i;
        return true;
    }

    /// <summary>
    /// Removes a record by path and keeps the cursor pointing at a sensible neighbor.
    /// In duplicates view it is removed from the stashed full collection too.
    /// Returns false if the path was not present.
    /// </summary>
    public bool Remove(string path)
    {
        var removedFromStash = RemoveFromStash(path);

        if (!_indexByPath.TryGetValue(path, out var idx))
            return removedFromStash;

        _records.RemoveAt(idx);
        RebuildIndexMap();

        if (_records.Count == 0)
            _index = -1;
        else if (idx < _index)
            _index--;
        else if (idx == _index)
            _index = Math.Min(_index, _records.Count - 1);

        return true;
    }

    private bool RemoveFromStash(string path)
    {
        if (_stashedRecords is null)
            return false;

        var idx = _stashedRecords.FindIndex(r => PathComparer.CommonPathComparer.Equals(r.Path, path));
        if (idx < 0)
            return false;

        _stashedRecords.RemoveAt(idx);
        if (idx < _stashedIndex)
            _stashedIndex--;

        return true;
    }

    /// <summary>
    /// Returns up to <paramref name="depth"/> paths on each side of the cursor plus
    /// the current one - the preload/cleanup window. Empty when there is no cursor.
    /// </summary>
    public string[] GetRange(int depth)
    {
        if (depth < 0 || (uint)_index >= (uint)_records.Count)
            return [];

        var start = Math.Max(0, _index - depth);
        var end = Math.Min(_records.Count - 1, _index + depth);

        var result = new string[end - start + 1];
        for (int i = start, j = 0; i <= end; i++, j++)
            result[j] = _records[i].Path;

        return result;
    }

    private void RebuildIndexMap()
    {
        _indexByPath.Clear();
        for (var i = 0; i < _records.Count; i++)
            _indexByPath[_records[i].Path] = i;
    }
}