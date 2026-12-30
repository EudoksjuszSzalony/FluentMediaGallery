namespace FluentMediaGallery.Core;

/// <summary>One worker-driven check at a time; watch registered sources only.</summary>
public sealed class AutoLibraryMonitor(DirectoryIndexer indexer) : IDisposable
{
    private static readonly TimeSpan FullInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(2);
    private readonly Dictionary<long, State> _states = new();
    private int _cursor;

    public async Task<ScanResult?> CheckAsync(IReadOnlyList<LibrarySource> sources, CancellationToken ct, IProgress<ScanActivity>? activity = null)
    {
        ct.ThrowIfCancellationRequested();
        var ids = sources.Select(s => s.Id).ToHashSet();
        foreach (var old in _states.Keys.Where(id => !ids.Contains(id)).ToArray())
        {
            _states[old].Dispose();
            _states.Remove(old);
        }
        foreach (var source in sources)
        {
            if (!_states.TryGetValue(source.Id, out var state))
                _states[source.Id] = new State(source);
            else state.Source = source;
        }
        if (sources.Count == 0) return null;

        // Round-robin to prevent a busy NAS or failed source starving the others.
        for (var n = 0; n < sources.Count; n++)
        {
            ct.ThrowIfCancellationRequested();
            var index = (_cursor + n) % sources.Count;
            var state = _states[sources[index].Id];
            state.TryStartWatcher();
            var work = state.TakeWork();
            if (work is null) continue;
            _cursor = (index + 1) % sources.Count;
            try
            {
                activity?.Report(new ScanActivity(state.Source.Root, state.Source.Root,
                    work.Full ? "Pełna kontrola" : "Sprawdzanie zdarzeń SMB"));
                var result = work.Full
                    ? await indexer.ScanAsync(state.Source, ct: ct, activity: activity)
                    : await indexer.ScanChangesAsync(state.Source, work.Paths, ct, activity);
                if (work.Full)
                {
                    state.RequestFull(result.Completed ? FullInterval : RetryInterval);
                }
                else if (result.RequiresReconcile)
                    state.RequestFull(TimeSpan.FromSeconds(15));
                return result;
            }
            catch (OperationCanceledException)
            {
                state.RequestFull(TimeSpan.Zero);
                throw;
            }
            catch
            {
                state.RequestFull(RetryInterval);
                throw;
            }
        }
        return null;
    }

    // Called after the automatic worker has stopped and a manual scan completes.
    public void MarkManualScan(ScanResult result)
    {
        if (_states.TryGetValue(result.SourceId, out var state) && result.Completed)
            state.MarkReconciled();
    }

    public void Dispose()
    {
        foreach (var state in _states.Values) state.Dispose();
        _states.Clear();
    }

    private sealed record Work(bool Full, string[] Paths);

    private sealed class State(LibrarySource source) : IDisposable
    {
        private readonly object _gate = new();
        private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
        private DateTime _fullDue = DateTime.UtcNow;
        private DateTime _firstEvent = DateTime.MaxValue;
        private DateTime _lastEvent = DateTime.MinValue;
        private DateTime _watchRetry = DateTime.MinValue;
        private bool _watchFailed;
        private FileSystemWatcher? _watcher;
        public LibrarySource Source { get; set; } = source;

        public void RequestFull(TimeSpan delay)
        {
            lock (_gate)
            {
                var due = DateTime.UtcNow + delay;
                if (due < _fullDue) _fullDue = due;
            }
        }

        public void MarkReconciled()
        {
            lock (_gate)
            {
                // Pending positive events are retained; periodic scan follows.
                _fullDue = DateTime.UtcNow + FullInterval;
            }
        }

        private void AddPath(string path)
        {
            if (DirectoryIndexer.IsExcluded(path, Source.Root) || MediaFormats.IsDownloadFragment(path)) return;
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                if (_paths.Count == 0) _firstEvent = now;
                _lastEvent = now;
                _paths.Add(path);
                if (_paths.Count > 4096)
                {
                    _paths.Clear();
                    _fullDue = now; // overflow is not evidence of deletion
                }
            }
        }

        public Work? TakeWork()
        {
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                if (now >= _fullDue)
                {
                    _fullDue = DateTime.MaxValue;
                    _paths.Clear(); // a complete traversal covers queued changes
                    return new Work(true, Array.Empty<string>());
                }
                if (_paths.Count == 0 ||
                    (now - _lastEvent < TimeSpan.FromSeconds(3) && now - _firstEvent < TimeSpan.FromSeconds(10)))
                    return null;
                var paths = _paths.ToArray();
                _paths.Clear();
                return new Work(false, paths);
            }
        }

        public void TryStartWatcher()
        {
            lock (_gate)
            {
                if (_watcher is not null && !_watchFailed) return;
                if (DateTime.UtcNow < _watchRetry) return;
                _watchRetry = DateTime.UtcNow + RetryInterval;
                _watchFailed = false;
            }
            DisposeWatcher();
            try
            {
                var watcher = new FileSystemWatcher(Source.Root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                        NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                    InternalBufferSize = 64 * 1024
                };
                _watcher = watcher;
                watcher.Created += (_, e) => AddPath(e.FullPath);
                watcher.Changed += (_, e) =>
                {
                    if (MediaFormats.Identify(e.FullPath) is not null) AddPath(e.FullPath);
                };
                watcher.Deleted += (_, e) =>
                {
                    if (!DirectoryIndexer.IsExcluded(e.FullPath, Source.Root) &&
                        !MediaFormats.IsDownloadFragment(e.FullPath)) RequestFull(TimeSpan.FromMinutes(1));
                };
                watcher.Renamed += (_, e) =>
                {
                    AddPath(e.FullPath);
                    if (!DirectoryIndexer.IsExcluded(e.OldFullPath, Source.Root) &&
                        !MediaFormats.IsDownloadFragment(e.OldFullPath)) RequestFull(TimeSpan.FromMinutes(1));
                };
                watcher.Error += (_, _) =>
                {
                    lock (_gate)
                    {
                        _watchFailed = true;
                        _watchRetry = DateTime.UtcNow + RetryInterval;
                    }
                    RequestFull(TimeSpan.Zero);
                };
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                ArgumentException or InvalidOperationException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
            {
                DisposeWatcher();
                RequestFull(RetryInterval);
            }
        }

        private void DisposeWatcher()
        {
            _watcher?.Dispose();
            _watcher = null;
        }

        public void Dispose() => DisposeWatcher();
    }
}
