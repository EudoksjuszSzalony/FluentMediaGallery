namespace FluentMediaGallery.Core;

public sealed class DirectoryIndexer(LibraryDatabase database)
{
    private const int BatchSize = 1024;
    private static readonly EnumerationOptions Enumeration = new()
    {
        RecurseSubdirectories = false, IgnoreInaccessible = false,
        AttributesToSkip = 0, BufferSize = 64 * 1024
    };

    private static readonly string[] ExcludedVolumeFolders = ["$RECYCLE.BIN", "System Volume Information"];
    private static readonly string AppData = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluentMediaGallery");

    internal static bool IsExcluded(string path, string root)
    {
        if (path.Equals(AppData, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(AppData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return true;
        var volumeRoot = Path.GetPathRoot(root);
        if (volumeRoot is null) return false;
        // Match descendants too, so a watcher over an entire drive never
        // reacts to its recycle bin or our own thumbnail-cache churn.
        foreach (var name in ExcludedVolumeFolders)
        {
            var excluded = Path.Combine(volumeRoot, name);
            if (path.Equals(excluded, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(excluded + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsWithinSource(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static MediaFile? ToMedia(FileInfo info)
    {
        var kind = MediaFormats.Identify(info.Name);
        return kind.HasValue ? new MediaFile(info.FullName, info.Name, kind.Value,
            info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks) : null;
    }

    // One source traversal at a time by the caller. Always run on a worker.
    public async Task<ScanResult> ScanAsync(LibrarySource source, IProgress<int>? progress = null,
        CancellationToken ct = default, IProgress<ScanActivity>? activity = null)
    {
        await ForegroundMediaPriority.WaitAsync(ct);
        activity?.Report(new ScanActivity(source.Root, source.Root, "Sprawdzanie dostępności"));
        if (!Directory.Exists(source.Root))
        {
            await database.SetSourceStateAsync(source.Id, false, "Source unavailable; index preserved.", false, ct);
            return new ScanResult(source.Id, 0, 0, false, false);
        }

        // Reading the existing index once avoids 183k individual DB queries
        // and writes. Remove observed paths from the snapshot as we enumerate.
        activity?.Report(new ScanActivity(source.Root, source.Root, "Odczyt indeksu SQLite"));
        var unseen = await database.GetActiveScanSnapshotAsync(source.Id, ct);
        var generation = DateTime.UtcNow.Ticks;
        var state = new Traversal(source, generation, database, unseen, progress, ct, activity);
        await state.WalkAsync(source.Root);
        await state.FlushAsync();
        ct.ThrowIfCancellationRequested();

        state.Report(source.Root, "Weryfikacja i zapis stanu", true);
        await ForegroundMediaPriority.WaitAsync(ct);
        var online = Directory.Exists(source.Root);
        var completed = state.Errors == 0 && online;
        var missing = completed
            ? await database.MarkMissingIdsAsync(source.Id, unseen.Values.Select(item => item.Id), ct) : 0;
        var errorText = !online ? "Source became unavailable; index preserved."
            : state.Errors == 0 ? null : "Encountered " + state.Errors + " filesystem errors; no deletions reconciled.";
        await database.SetSourceStateAsync(source.Id, online, errorText, completed, ct);
        progress?.Report(state.Scanned);
        return new ScanResult(source.Id, state.Scanned, state.Errors, completed, online, state.Changed, missing);
    }

    // Only positive discoveries. Deleted paths and lost notifications are
    // reconciled by a later complete scan, never by File.Exists alone.
    public async Task<ScanResult> ScanChangesAsync(LibrarySource source, IReadOnlyList<string> paths,
        CancellationToken ct = default, IProgress<ScanActivity>? activity = null)
    {
        var state = new Traversal(source, DateTime.UtcNow.Ticks, database, null, null, ct, activity);
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await ForegroundMediaPriority.WaitAsync(ct);
            try
            {
                if (!IsWithinSource(path, source.Root) || IsExcluded(path, source.Root) ||
                    MediaFormats.IsDownloadFragment(path)) continue;
                // Do not follow reparse points, even when the path came from a watcher.
                state.Report(path, "Sprawdzanie zmiany");
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                var parent = Path.GetDirectoryName(path);
                while (parent is not null && IsWithinSource(parent, source.Root) &&
                    !string.Equals(Path.TrimEndingDirectorySeparator(parent),
                        Path.TrimEndingDirectorySeparator(source.Root), StringComparison.OrdinalIgnoreCase))
                {
                    if (IsExcluded(parent, source.Root) ||
                        (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) break;
                    parent = Path.GetDirectoryName(parent);
                }
                if (parent is null || !string.Equals(Path.TrimEndingDirectorySeparator(parent),
                    Path.TrimEndingDirectorySeparator(source.Root), StringComparison.OrdinalIgnoreCase)) continue;
                if ((attrs & FileAttributes.Directory) != 0)
                    await state.WalkAsync(path);
                else if (ToMedia(new FileInfo(path)) is { } media)
                    await state.ObserveAsync(media);
            }
            catch (IOException) { state.Errors++; }
            catch (UnauthorizedAccessException) { state.Errors++; }
        }
        await state.FlushAsync();
        return new ScanResult(source.Id, state.Scanned, state.Errors, state.Errors == 0,
            true, state.Changed, 0, state.Errors != 0);
    }

    private sealed class Traversal(LibrarySource source, long generation, LibraryDatabase database,
        Dictionary<string, ScanSnapshotEntry>? unseen, IProgress<int>? progress, CancellationToken ct, IProgress<ScanActivity>? activity)
    {
        private readonly List<MediaFile> _batch = new(BatchSize);
        public int Scanned { get; private set; }
        public int Changed { get; private set; }
        public int Errors { get; set; }
        private long _lastReport = long.MinValue;
        public void Report(string path, string stage, bool force = false)
        {
            var now = Environment.TickCount64;
            if (!force && _lastReport != long.MinValue && now - _lastReport < 500) return;
            _lastReport = now;
            activity?.Report(new ScanActivity(source.Root, path, stage, Scanned, Changed, Errors));
        }

        public async Task ObserveAsync(MediaFile file)
        {
            Scanned++;
            if (unseen is null || !unseen.Remove(file.FullPath, out var previous) || !previous.Matches(file))
            {
                _batch.Add(file);
                if (_batch.Count >= BatchSize) await FlushAsync();
            }
            if (Scanned % BatchSize == 0) progress?.Report(Scanned);
            Report(file.FullPath, "Sprawdzanie plików");
        }

        public async Task FlushAsync()
        {
            if (_batch.Count == 0) return;
            Changed += await database.UpsertBatchAsync(source.Id, generation, _batch, ct, changedOnly: true);
            _batch.Clear();
        }

        public async Task WalkAsync(string root)
        {
            var queue = new Stack<string>();
            queue.Push(root);
            while (queue.TryPop(out var directory))
            {
                await ForegroundMediaPriority.WaitAsync(ct);
                Report(directory, "Przeszukiwanie katalogu");
                try
                {
                    // Windows directory enumeration already carries attributes,
                    // size and timestamps. Do not query each path again via SMB.
                    foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", Enumeration))
                    {
                        await ForegroundMediaPriority.WaitAsync(ct);
                        try
                        {
                            if (IsExcluded(entry.FullName, source.Root) ||
                                (entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if (entry is DirectoryInfo)
                                queue.Push(entry.FullName);
                            else if (entry is FileInfo info && ToMedia(info) is { } file)
                                await ObserveAsync(file);
                        }
                        catch (IOException) { Errors++; }
                        catch (UnauthorizedAccessException) { Errors++; }
                    }
                }
                catch (IOException) { Errors++; }
                catch (UnauthorizedAccessException) { Errors++; }
            }
        }
    }
}
