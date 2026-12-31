using System.Collections.ObjectModel;
using FluentMediaGallery.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls.Primitives;
using VirtualKey = Windows.System.VirtualKey;

namespace FluentMediaGallery.App;

public sealed partial class MainWindow : Window
{
    private const int PageSize = GalleryWindowPolicy.BatchSize;

    private readonly LibraryDatabase _database = new();
    private readonly DirectoryIndexer _indexer;
    private readonly AutoLibraryMonitor _autoMonitor;
    private readonly NasWorkerSync _nasSync;
    private Dictionary<long, NasWorkerMapping> _nasMappings = new();
    private int _nasRoundRobin;
    private bool _nasSettingsBusy;
    private readonly DispatcherQueueTimer _autoIndexTimer;
    private readonly DispatcherQueueTimer _autoUiRefreshTimer;
    private bool _autoUiRefreshActive;
    private long _nextAutoRefreshAt;
    private readonly DispatcherQueueTimer _priorityStatusTimer;
    private Task<ScanResult?>? _autoCheckTask;
    private CancellationTokenSource? _autoCheckCancellation;
    private bool _manualScanActive;
    private ScanActivity? _autoActivity;
    private long _autoActivityAt;
    private long _autoStartedAt;
    private bool _autoRefreshPending;
    private bool _autoTreePending;
    private bool _autoTransition;
    private readonly RatingImportService _ratingImporter;
    private readonly FavoritesService _favorites;
    private readonly ObservableCollection<SourceRow> _sources = new();
    private readonly ObservableCollection<FolderNodeRow> _folderRows = new();
    private readonly HashSet<string> _expandedFolders = new(StringComparer.OrdinalIgnoreCase);
    private string? _selectedFolderPath;
    private readonly ObservableCollection<MediaRow> _rows = new();
    private readonly ObservableCollection<RiverRow> _riverRows = new();
    private bool _riverReflowPending;
    private long _lastGalleryMovement;
    private double _lastGalleryOffset;
    private int _scrollInputVersion;
    private readonly DispatcherQueueTimer _riverReflowTimer;
    private double _lastRiverWidth;
    private readonly ShellThumbnailCache _thumbnailCache = new();
    private readonly List<ViewerWindow> _openViewers = new();
    private readonly DispatcherQueue _uiDispatcher;

    private CancellationTokenSource? _activeOperation;
    private MediaEntry? _selectedMedia;
    private long? _selectedSourceId;
    private int _currentPage;
    private int _windowStartOffset;
    private long _matchedCount;
    private string _sortKey = "modified-desc";
    private string _layoutKey = "square";
    private bool _applyingPreferences;
    private bool _loadingMore;
    private bool _suppressScrollPaging;
    private bool _resizingSidebar;
    private bool _timelineDragging;
    private double _timelineDragFraction;
    private long _railMinTicks, _railMaxTicks;
    private int _railZoom = DateRailPolicy.DefaultZoom;
    private bool _railWheelBusy;
    private int _railWheelSteps;
    private bool _railHovering;
    private double _railHoverFraction;
    private int _timelineSeekVersion;
    private bool _pagingBoundaryArmed = true;
    private CancellationTokenSource? _dimensionProbeCancellation;

    private long _timelineMinTicks;
    private long _timelineMaxTicks;
    private readonly HashSet<ScrollViewer> _trackedGalleryScrolls = new();
    private ScrollViewer? _squareScroll;
    private ScrollViewer? _riverScroll;
    private int _queryVersion;
    private bool _isReady;
    private bool _metadataWriteConfirmed;
    private bool _favoriteBusy;
    private bool _registeringLocation;
    private bool _loadingPage;
    private int _folderTreeVersion;
    private GalleryViewContext? _appliedContext;

    private GalleryViewContext CaptureContext() => new(_selectedSourceId, _selectedFolderPath,
        FavoritesOnly.IsChecked == true, SearchBox.Text.Trim(), _sortKey);

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(MainTitleDragRegion);
        AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        AppWindow.TitleBar.ButtonForegroundColor = Microsoft.UI.Colors.White;
        AppWindow.TitleBar.ButtonHoverBackgroundColor =
            Microsoft.UI.ColorHelper.FromArgb(255, 65, 68, 74);

        _indexer = new DirectoryIndexer(_database);
        _autoMonitor = new AutoLibraryMonitor(_indexer);
        _nasSync = new NasWorkerSync(_database);
        _ratingImporter = new RatingImportService(_database, new ShellRatingReader());
        _favorites = new FavoritesService(_database, new ShellRatingReader(), new ShellRatingWriter());
        _uiDispatcher = DispatcherQueue.GetForCurrentThread();
        _autoIndexTimer = _uiDispatcher.CreateTimer();
        _autoIndexTimer.Interval = TimeSpan.FromSeconds(5);
        _autoIndexTimer.IsRepeating = true;
        _autoIndexTimer.Tick += async (_, _) => await AutoIndexTickAsync();
        _autoUiRefreshTimer = _uiDispatcher.CreateTimer();
        _autoUiRefreshTimer.Interval = TimeSpan.FromMilliseconds(500);
        _autoUiRefreshTimer.IsRepeating = true;
        _autoUiRefreshTimer.Tick += async (_, _) => await FlushAutomaticViewAsync();
        _autoUiRefreshTimer.Start();
        _priorityStatusTimer = _uiDispatcher.CreateTimer();
        _priorityStatusTimer.Interval = TimeSpan.FromMilliseconds(250);
        _priorityStatusTimer.IsRepeating = true;
        _priorityStatusTimer.Tick += (_, _) => RefreshForegroundStatus();
        _priorityStatusTimer.Start();
        _riverReflowTimer = _uiDispatcher.CreateTimer();
        _riverReflowTimer.Interval = TimeSpan.FromMilliseconds(150);
        _riverReflowTimer.IsRepeating = true;
        _riverReflowTimer.Tick += async (_, _) => await ApplyPendingRiverReflowAsync();

        SourceItems.ItemsSource = _folderRows;
        MediaItems.ItemsSource = _rows;
        RiverItems.ItemsSource = _riverRows;
        ViewerFilmstrip.ItemsSource = _rows;
        LayoutRoot.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(Viewer_KeyDown), true);
        Closed += (_, _) =>
        {
            _isReady = false;
            ++_queryVersion;
            _riverReflowTimer.Stop();
            ++_folderTreeVersion;
            ++_timelineSeekVersion;
            _activeOperation?.Cancel();
            _autoIndexTimer.Stop();
            _autoUiRefreshTimer.Stop();
            _priorityStatusTimer.Stop();
            _autoCheckCancellation?.Cancel();
            var running = _autoCheckTask;
            _ = Task.Run(async () =>
            {
                try { if (running is not null) await running; } catch { }
                _autoMonitor.Dispose();
            });
            _dimensionProbeCancellation?.Cancel();
            foreach (var row in _rows) row.ReleaseThumbnail();
        };

        // Open persisted SQLite first; network discovery starts after the UI loads.
        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            await _database.InitializeAsync();
            _nasMappings = NasWorkerPreferences.Load();
            _autoIndexTimer.Interval = TimeSpan.FromSeconds(_nasMappings.Count > 0 ? 2 : 5);
            _isReady = true;
            await ReloadSourcesAsync();
            await LoadSavedViewAsync();
            await LoadPageAsync();
            OperationStatus.Text = "Gotowe. Automatyczne wykrywanie zmian działa w tle."; 
            if (AutoIndexBox.IsChecked == true) _autoIndexTimer.Start();
            // Resume indexed ratings independently of automatic filesystem discovery.
            // A user cancellation stops this run; the next launch can resume.
            if (_isReady && _activeOperation is null && (await _database.GetRatingProgressAsync()).Pending > 0)
                await RunRatingImportAsync(null);
        }
        catch (Exception ex)
        {
            OperationStatus.Text = "Nie udało się otworzyć bazy: " + ex.Message;
            _isReady = false;
        }
    }

    private async Task ReloadSourcesAsync()
    {
        var sources = await _database.ListSourcesAsync();
        _sources.Clear();
        foreach (var source in sources) _sources.Add(new SourceRow(source));
        if (_selectedSourceId.HasValue && sources.All(s => s.Id != _selectedSourceId))
        {
            _selectedSourceId = null;
            _selectedFolderPath = null;
        }

        await ReloadFolderTreeAsync();
        UpdateHeader();
    }

    private async Task ReloadFolderTreeAsync()
    {
        var version = ++_folderTreeVersion;
        var rows = new List<FolderNodeRow>();
        // Pinned entries stay at the top even when the ordinary source tree is expanded.
        var shortcuts = await _database.ListShortcutsAsync();
        foreach (var shortcut in shortcuts)
            await AppendFolderAsync(rows, shortcut.SourceId, shortcut.FolderPath, 0,
                isRoot: false, "Skrót · ten sam indeks", shortcut.FolderPath);

        foreach (var root in _sources.ToArray())
            await AppendFolderAsync(rows, root.Source.Id, root.Source.Root, 0,
                isRoot: true, root.Status);

        if (version != _folderTreeVersion || !_isReady) return;

        // Keep existing containers in place. New or removed descendants receive
        // native AddDeleteThemeTransition/RepositionThemeTransition animations.
        static bool SameNode(FolderNodeRow a, FolderNodeRow b) =>
            a.SourceId == b.SourceId && a.IsRoot == b.IsRoot &&
            a.IsShortcut == b.IsShortcut && a.Depth == b.Depth &&
            string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(a.ShortcutRootPath, b.ShortcutRootPath, StringComparison.OrdinalIgnoreCase);

        var prefix = 0;
        while (prefix < _folderRows.Count && prefix < rows.Count &&
               SameNode(_folderRows[prefix], rows[prefix]))
        {
            if (_folderRows[prefix].Chevron != rows[prefix].Chevron ||
                _folderRows[prefix].Status != rows[prefix].Status)
                _folderRows[prefix] = rows[prefix];
            prefix++;
        }
        var suffix = 0;
        while (suffix < _folderRows.Count - prefix &&
               suffix < rows.Count - prefix &&
               SameNode(_folderRows[_folderRows.Count - 1 - suffix],
                   rows[rows.Count - 1 - suffix]))
        {
            var oldIndex = _folderRows.Count - 1 - suffix;
            var newRow = rows[rows.Count - 1 - suffix];
            if (_folderRows[oldIndex].Chevron != newRow.Chevron ||
                _folderRows[oldIndex].Status != newRow.Status)
                _folderRows[oldIndex] = newRow;
            suffix++;
        }

        while (_folderRows.Count > prefix + suffix)
            _folderRows.RemoveAt(prefix);
        for (var i = prefix; i < rows.Count - suffix; i++)
            _folderRows.Insert(i, rows[i]);
    }

    private async Task AppendFolderAsync(List<FolderNodeRow> rows, long sourceId,
        string folder, int depth, bool isRoot, string status, string? shortcutRootPath = null)
    {
        var expanded = _expandedFolders.Contains(FolderNodeRow.MakeExpansionKey(sourceId, folder, shortcutRootPath));
        var isShortcut = shortcutRootPath is not null && depth == 0;
        rows.Add(new FolderNodeRow(sourceId, folder, depth, isRoot, isShortcut, expanded,
            status, shortcutRootPath));
        if (!expanded || depth >= 20) return;

        var children = await _database.GetIndexedChildFoldersAsync(sourceId, folder);
        foreach (var child in children)
            await AppendFolderAsync(rows, sourceId, child, depth + 1, false, "", shortcutRootPath);
    }

    private void UpdateHeader()
    {
        if (_selectedFolderPath is not null)
        {
            HeaderTitle.Text = System.IO.Path.GetFileName(_selectedFolderPath.TrimEnd('\\'));
            return;
        }
        var selected = _sources.FirstOrDefault(s => s.Source.Id == _selectedSourceId);
        HeaderTitle.Text = selected?.Title ?? "Wszystkie media";
    }

    private string CurrentViewKey()
    {
        if (_selectedFolderPath is not null)
            return "folder:" + _selectedFolderPath.ToUpperInvariant();
        if (_selectedSourceId is not null)
            return "source:" + _selectedSourceId.Value;
        return FavoritesOnly.IsChecked == true ? "favorites" : "all";
    }

    private async Task LoadSavedViewAsync()
    {
        if (!_isReady) return;
        var key = CurrentViewKey();
        var pref = await _database.GetViewPreferenceAsync(key);
        if (!_isReady || key != CurrentViewKey()) return;
        _sortKey = pref.SortKey;
        _layoutKey = pref.LayoutKey;
        _applyingPreferences = true;
        try
        {
            UpdateSortCaption();
            ViewModeBox.SelectedItem = ViewModeBox.Items.Cast<ComboBoxItem>()
                .FirstOrDefault(i => i.Tag?.ToString() == _layoutKey);
            ApplyLayoutMode();
        }
        finally { _applyingPreferences = false; }
    }

    private void ApplyLayoutMode()
    {
        MediaItems.Visibility = _layoutKey == "river" ? Visibility.Collapsed : Visibility.Visible;
        RiverItems.Visibility = _layoutKey == "river" ? Visibility.Visible : Visibility.Collapsed;
    }

    private Task RebuildRiverAsync()
    {
        _riverReflowPending = false;
        if (_layoutKey != "river")
        {
            _riverRows.Clear();
            return Task.CompletedTask;
        }

        // Stable page boundaries prevent eviction of the first batch from
        // repacking every remaining row. Layout is pure arithmetic, no file IO;
        // compute and apply in one UI turn rather than awaiting between edits.
        var width = RiverItems.ActualWidth > 1 ? RiverItems.ActualWidth
            : MediaItems.ActualWidth > 1 ? MediaItems.ActualWidth : 1050;
        var rows = new List<RiverRow>();
        // Keep the original overall date caption only at the absolute start.
        var rangeLabel = _windowStartOffset == 0 && _timelineMinTicks > 0 &&
            _timelineMaxTicks >= _timelineMinTicks
            ? $"{new DateTime(_timelineMinTicks, DateTimeKind.Utc).ToLocalTime():d MMMM yyyy} – " +
              $"{new DateTime(_timelineMaxTicks, DateTimeKind.Utc).ToLocalTime():d MMMM yyyy}"
            : "";
        foreach (var page in _rows.Chunk(PageSize))
            rows.AddRange(RiverLayout.Build(page, width, rows.Count == 0 ? rangeLabel : ""));

        // Preserve the actual overlapping RiverRow objects. A prefix eviction
        // is a prefix removal, not a reset/replacement of the entire ListView.
        var oldByFirst = _riverRows.Where(row => row.Tiles.Count > 0)
            .ToDictionary(row => row.Tiles[0].Media);
        for (var i = 0; i < rows.Count; i++)
            if (oldByFirst.TryGetValue(rows[i].Tiles[0].Media, out var old) &&
                SameRiverRow(old, rows[i])) rows[i] = old;

        var keep = new HashSet<RiverRow>(rows, ReferenceEqualityComparer.Instance);
        for (var i = _riverRows.Count - 1; i >= 0; i--)
            if (!keep.Contains(_riverRows[i])) _riverRows.RemoveAt(i);
        for (var i = 0; i < rows.Count; i++)
        {
            if (i < _riverRows.Count && ReferenceEquals(_riverRows[i], rows[i])) continue;
            _riverRows.Insert(i, rows[i]);
        }
        return Task.CompletedTask;
    }

    private async Task ApplyPendingRiverReflowAsync()
    {
        if (!_riverReflowPending || !_isReady || _layoutKey != "river")
        {
            _riverReflowTimer.Stop();
            return;
        }
        if (_loadingPage || _loadingMore || _suppressScrollPaging || _timelineDragging ||
            Environment.TickCount64 - _lastGalleryMovement < 250) return;
        var version = _queryVersion;
        var timeline = _timelineSeekVersion;
        var oldOffset = CurrentGalleryScroll()?.VerticalOffset ?? 0;
        var anchor = CaptureScrollAnchor(oldOffset);
        _suppressScrollPaging = true;
        try
        {
            await RebuildRiverAsync();
            await RestoreGalleryScrollAsync(anchor, oldOffset, version);
        }
        catch (Exception ex)
        {
            if (version == _queryVersion) OperationStatus.Text = "Wymiary miniatur: " + ex.Message;
        }
        finally
        {
            if (version == _queryVersion && timeline == _timelineSeekVersion) _suppressScrollPaging = false;
        }
    }

    private void ScheduleDimensionProbe()
    {
        _dimensionProbeCancellation?.Cancel();
        _dimensionProbeCancellation = new CancellationTokenSource();
        var token = _dimensionProbeCancellation.Token;
        var generation = _queryVersion;
        if (_layoutKey != "river") return;
        var firstVisible = Math.Max(0, EstimateVisibleMediaIndex());
        var visible = _rows.Select((row, index) => (row, index))
            .Where(item => item.row.Entry.PixelWidth <= 0 || item.row.Entry.PixelHeight <= 0)
            .OrderBy(item => Math.Abs(item.index - firstVisible)).Select(item => item.row).ToArray();
        if (visible.Length == 0) return;

        // Do not await this work from painting, scrolling, or timeline handlers.
        // Offline SMB reads may take seconds; gray placeholders remain responsive.
        _ = ProbeAsync();
        async Task ProbeAsync()
        {
            try
            {
                foreach (var chunk in visible.Chunk(24))
                {
                    var found = await Task.Run(() =>
                        RiverLayout.ProbeMissingDimensionsAsync(chunk, token), token);
                    token.ThrowIfCancellationRequested();
                    if (generation != _queryVersion) return;
                    if (found.Count == 0) continue;
                    await _database.CacheImageDimensionsAsync(found, token);
                    token.ThrowIfCancellationRequested();
                    if (generation != _queryVersion) return;

                    var measured = found.ToDictionary(d => d.Id);
                    foreach (var row in _rows)
                    {
                        if (!measured.TryGetValue(row.Entry.Id, out var d) ||
                            row.Entry.LastWriteUtcTicks != d.ModifiedUtcTicks ||
                            row.Entry.Size != d.Size) continue;
                        row.UpdateEntry(row.Entry with
                        {
                            PixelWidth = d.Width, PixelHeight = d.Height
                        });
                    }
                    // Coalesce dimension changes and reflow only when the user
                    // has stopped scrolling. Paging itself applies pending geometry.
                    _riverReflowPending = true;
                    _riverReflowTimer.Start();
                }
            }
            catch (OperationCanceledException) { /* User moved to another page. */ }
            catch (Exception ex)
            {
                if (generation == _queryVersion)
                    OperationStatus.Text = "Wymiary miniatur: " + ex.Message;
            }
        }
    }

    private static bool SameRiverRow(RiverRow a, RiverRow b)
    {
        if (a.Header != b.Header || a.Tiles.Count != b.Tiles.Count ||
            a.CanvasHeight != b.CanvasHeight || a.CanvasWidth != b.CanvasWidth)
            return false;
        for (var i = 0; i < a.Tiles.Count; i++)
        {
            // An identical media ID is not enough: after a view reload the
            // previous MediaRow (and its thumbnail work) is canceled. Reuse
            // rows only when they still reference the SAME live MediaRow.
            if (!ReferenceEquals(a.Tiles[i].Media, b.Tiles[i].Media) ||
                a.Tiles[i].Left != b.Tiles[i].Left ||
                a.Tiles[i].Top != b.Tiles[i].Top ||
                a.Tiles[i].ImageWidth != b.Tiles[i].ImageWidth ||
                a.Tiles[i].ImageHeight != b.Tiles[i].ImageHeight)
                return false;
        }
        return true;
    }

    private void RiverItems_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isReady || _layoutKey != "river" ||
            Math.Abs(e.NewSize.Width - _lastRiverWidth) < 24) return;
        _lastRiverWidth = e.NewSize.Width;
        _riverReflowPending = true;
        _lastGalleryMovement = Environment.TickCount64;
        _riverReflowTimer.Start();
    }

    private void RiverItems_ContainerContentChanging(ListViewBase sender,
        ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not RiverRow row) return;
        foreach (var tile in row.Tiles)
            tile.Media.EnsureThumbnail(_thumbnailCache, _uiDispatcher);
    }

    private async void RiverTile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MediaRow row })
            await OpenMediaAsync(row);
    }

    private async Task LoadPageAsync(int? requestedOffset = null, bool automatic = false)
    {
        if (!_isReady) return;
        var context = requestedOffset.HasValue || automatic ? _appliedContext : CaptureContext();
        if (context is null) return;
        var oldOffset = CurrentGalleryScroll()?.VerticalOffset ?? 0;
        var oldStart = _windowStartOffset;
        var oldCount = _rows.Count;
        var inputVersion = _scrollInputVersion;
        var anchor = automatic && (oldStart > 0 || oldOffset > 4) ? CaptureScrollAnchor(oldOffset) : null;
        var version = ++_queryVersion;
        if (!requestedOffset.HasValue) ++_timelineSeekVersion;
        _riverReflowPending = false;
        _loadingPage = true;
        _dimensionProbeCancellation?.Cancel();
        _pagingBoundaryArmed = false;
        if (requestedOffset.HasValue)
            GalleryLoadingOverlay.Visibility = Visibility.Visible;
        try
        {
            var search = context.Search;
            var favorites = context.FavoritesOnly;
            // An explicit seek uses the count and date bounds already fetched
            // for this same filter. Avoid re-running full-library COUNT/MIN/MAX
            // before retrieving a distant 100-row SQLite page.
            var count = requestedOffset.HasValue && !automatic
                ? _matchedCount
                : await _database.CountFilteredAsync(context.SourceId, favorites, search,
                    folderPath: context.FolderPath);
            var target = requestedOffset.GetValueOrDefault();
            if (anchor is { } saved)
            {
                var position = await _database.GetOffsetForMediaIdAsync(saved.MediaId, favorites, search,
                    context.SourceId, context.FolderPath, context.SortKey);
                target = (int)Math.Clamp(position ?? oldStart, 0, int.MaxValue);
            }
            var nextOffset = Math.Min(target, Math.Max(0, (int)count - 1));
            nextOffset = Math.Max(0, (nextOffset / PageSize) * PageSize);
            var limit = automatic ? Math.Clamp(oldCount, PageSize, GalleryWindowPolicy.MaxRetainedMedia) :
                requestedOffset.HasValue ? PageSize * 2 : PageSize;
            // Keep the window aligned to complete absolute pages after refresh.
            limit = Math.Min(GalleryWindowPolicy.MaxRetainedMedia, ((limit + PageSize - 1) / PageSize) * PageSize);
            var items = await _database.GetPageAsync(nextOffset, limit,
                favorites, search, sourceId: context.SourceId,
                folderPath: context.FolderPath, sortKey: context.SortKey);
            if (version != _queryVersion) return;

            if (!requestedOffset.HasValue || automatic)
            {
                var date = await _database.GetDateRangeAsync(context.SourceId, favorites,
                    search, context.FolderPath, context.SortKey.StartsWith("created", StringComparison.Ordinal));
                if (version != _queryVersion) return;
                if (automatic && (inputVersion != _scrollInputVersion ||
                    Math.Abs((CurrentGalleryScroll()?.VerticalOffset ?? 0) - oldOffset) > 2 || _timelineDragging))
                {
                    _autoRefreshPending = true;
                    _pagingBoundaryArmed = true;
                    ScheduleDimensionProbe();
                    return;
                }
                _timelineMinTicks = date.Minimum;
                _timelineMaxTicks = date.Maximum;
                if (!automatic) _railMinTicks = _railMaxTicks = 0;
            }
            _matchedCount = count;
            _appliedContext = context;
            _windowStartOffset = nextOffset;
            _currentPage = nextOffset / PageSize;
            _suppressScrollPaging = true;
            if (automatic) ReconcileGalleryRows(items);
            else
            {
                foreach (var staleRow in _rows) staleRow.ReleaseThumbnail();
                _rows.Clear();
                foreach (var item in items) _rows.Add(new MediaRow(item));
            }
            UpdateGalleryProgress();
            ApplyLayoutMode();
            await RebuildRiverAsync();
            if (version != _queryVersion) return;
            GalleryLoadingOverlay.Visibility = Visibility.Collapsed;
            var seekAnchor = requestedOffset.HasValue && _rows.Count > 0
                ? new ScrollAnchor(_rows[Math.Clamp(target - nextOffset, 0, _rows.Count - 1)].Entry.Id, 0) : (ScrollAnchor?)null;
            if (anchor is not null || seekAnchor is not null)
            {
                var resolved = anchor ?? seekAnchor;
                await RestoreGalleryScrollAsync(resolved, ResolveScrollAnchor(resolved) ?? 0, version);
                if (version != _queryVersion) return;
                _suppressScrollPaging = false;
                _pagingBoundaryArmed = true;
                UpdateTimelinePosition();
            }
            else ResetGalleryScroll();
            ScheduleDimensionProbe();
        }
        catch (Exception ex)
        {
            if (version == _queryVersion)
            {
                _suppressScrollPaging = false;
                _pagingBoundaryArmed = true;
                GalleryLoadingOverlay.Visibility = Visibility.Collapsed;
                OperationStatus.Text = "Błąd odczytu galerii: " + ex.Message;
                if (automatic) { _autoRefreshPending = true; _nextAutoRefreshAt = Environment.TickCount64 + 3000; }
            }
        }
        finally
        {
            if (version == _queryVersion) _loadingPage = false;
        }
    }

    private void ReconcileGalleryRows(IReadOnlyList<MediaEntry> items)
    {
        // Preserve decoded thumbnails for identical file versions after a watcher
        // refresh. Only evicted or modified files receive new row instances.
        var existing = _rows.GroupBy(row => row.Entry.Id).ToDictionary(group => group.Key, group => group.First());
        var desired = new List<MediaRow>(items.Count);
        foreach (var item in items)
        {
            if (existing.TryGetValue(item.Id, out var row) &&
                row.Entry.Size == item.Size && row.Entry.LastWriteUtcTicks == item.LastWriteUtcTicks &&
                row.Entry.Kind == item.Kind && row.Entry.FullPath == item.FullPath)
            {
                if (row.Entry != item) row.UpdateEntry(item);
                desired.Add(row);
            }
            else desired.Add(new MediaRow(item));
        }
        var keep = desired.ToHashSet();
        for (var index = _rows.Count - 1; index >= 0; index--)
        {
            if (keep.Contains(_rows[index])) continue;
            var old = _rows[index];
            _rows.RemoveAt(index);
            old.ReleaseThumbnail();
        }
        for (var index = 0; index < desired.Count; index++)
        {
            if (index < _rows.Count && ReferenceEquals(_rows[index], desired[index])) continue;
            var previous = _rows.IndexOf(desired[index]);
            if (previous >= 0) _rows.Move(previous, index);
            else _rows.Insert(index, desired[index]);
        }
    }

    private void UpdateGalleryProgress()
    {
        var from = _rows.Count == 0 ? 0 : _windowStartOffset + 1;
        var to = _windowStartOffset + _rows.Count;
        PageLabel.Text = $"W pamięci {from:N0}–{to:N0} z {_matchedCount:N0} " +
            $"(maks. {GalleryWindowPolicy.MaxRetainedMedia}). Przewijaj w obu kierunkach.";
        LibrarySummary.Text = $"{_matchedCount:N0} mediów • {_sortKey} • {_layoutKey} • SQLite";
        RenderTimelineMarkers();
        if (!_timelineDragging) UpdateTimelinePosition();
    }

    private bool TimelineUsesDate =>
        _sortKey.StartsWith("modified", StringComparison.Ordinal) ||
        _sortKey.StartsWith("created", StringComparison.Ordinal);

    private long VisibleDateTicks()
    {
        if (_rows.Count == 0) return _timelineMaxTicks;
        var index = -1;
        if (CurrentGalleryScroll() is { } scroll && CaptureRealizedAnchor(scroll) is { } actual)
            index = _rows.ToList().FindIndex(r => r.Entry.Id == actual.MediaId);
        if (index < 0) index = EstimateVisibleMediaIndex();
        var entry = _rows[Math.Clamp(index, 0, _rows.Count - 1)].Entry;
        return _sortKey.StartsWith("created", StringComparison.Ordinal) && entry.CreatedUtcTicks > 0
            ? entry.CreatedUtcTicks : entry.LastWriteUtcTicks;
    }

    private bool FollowRail(long ticks, bool reset = false)
    {
        var next = DateRailPolicy.Follow(_timelineMinTicks, _timelineMaxTicks, ticks, _railZoom,
            reset ? 0 : _railMinTicks, reset ? 0 : _railMaxTicks);
        if (next.Minimum == _railMinTicks && next.Maximum == _railMaxTicks) return false;
        _railMinTicks = next.Minimum;
        _railMaxTicks = next.Maximum;
        return true;
    }

    private double DateFraction(long ticks)
    {
        if (_railMaxTicks <= _railMinTicks) return 0;
        var ratio = Math.Clamp((ticks - (double)_railMinTicks) /
            (_railMaxTicks - (double)_railMinTicks), 0, 1);
        return _sortKey.EndsWith("-asc", StringComparison.Ordinal) ? ratio : 1 - ratio;
    }

    private long DateForFraction(double fraction)
    {
        var ratio = _sortKey.EndsWith("-asc", StringComparison.Ordinal) ? fraction : 1 - fraction;
        return _railMinTicks + (long)((_railMaxTicks - _railMinTicks) * Math.Clamp(ratio, 0d, 1d));
    }

    private string TimelineLabel(double fraction, string dateFormat = "dd.MM.yyyy")
    {
        if (TimelineUsesDate && _railMaxTicks >= _railMinTicks && _matchedCount > 0)
        {
            var ticks = Math.Clamp(DateForFraction(fraction), DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks);
            return new DateTime(ticks, DateTimeKind.Utc).ToLocalTime()
                .ToString(dateFormat, System.Globalization.CultureInfo.GetCultureInfo("pl-PL"));
        }
        if (_sortKey.StartsWith("rating", StringComparison.Ordinal))
        {
            var stars = Math.Clamp((int)Math.Round(fraction * 5), 0, 5);
            return (_sortKey.EndsWith("-asc", StringComparison.Ordinal) ? stars : 5 - stars) + "★";
        }
        if (_sortKey.StartsWith("favorites", StringComparison.Ordinal))
            return _sortKey.EndsWith("-asc", StringComparison.Ordinal)
                ? (fraction >= 0.5 ? "♥" : "—") : (fraction >= 0.5 ? "—" : "♥");
        return _sortKey.EndsWith("-asc", StringComparison.Ordinal)
            ? (fraction >= 0.5 ? "Z" : "A") : (fraction >= 0.5 ? "A" : "Z");
    }

    private void UpdateTimelinePosition()
    {
        if (_timelineDragging || !_isReady) return;
        var fraction = 0d;
        if (_rows.Count > 0)
        {
            if (TimelineUsesDate)
            {
                var ticks = VisibleDateTicks();
                if (FollowRail(ticks)) RenderTimelineMarkers();
                fraction = DateFraction(ticks);
            }
            else if (_matchedCount > 1)
            {
                var index = Math.Clamp(EstimateVisibleMediaIndex(), 0, _rows.Count - 1);
                fraction = Math.Clamp((_windowStartOffset + (double)index) / (_matchedCount - 1), 0, 1);
            }
        }
        MoveTimelineThumb(fraction);
        if (_railHovering) ShowTimelineBubble(_railHoverFraction);
    }

    private int EstimateVisibleMediaIndex()
    {
        var scroll = CurrentGalleryScroll();
        if (scroll is null) return 0;
        return EstimateMediaIndexAtOffset(scroll.VerticalOffset);
    }

    private int EstimateMediaIndexAtOffset(double offset)
    {
        var pixels = Math.Max(0, offset);
        if (_layoutKey != "river")
        {
            var wrap = MediaItems.ItemsPanelRoot as ItemsWrapGrid;
            var width = wrap?.ItemWidth > 0 ? wrap.ItemWidth : 260d;
            var columns = Math.Max(1, (int)Math.Floor(
                Math.Max(width, MediaItems.ActualWidth - 16) / width));
            var height = wrap?.ItemHeight > 0 ? wrap.ItemHeight : 260d;
            return Math.Min(_rows.Count - 1,
                (int)(pixels / height) * columns);
        }
        var index = 0;
        foreach (var band in _riverRows)
        {
            var h = band.CanvasHeight + 4 +
                (string.IsNullOrWhiteSpace(band.Header) ? 0 : 26);
            if (pixels < h) break;
            pixels -= h;
            index += band.Tiles.Count;
        }
        return Math.Clamp(index, 0, Math.Max(0, _rows.Count - 1));
    }

    private void MoveTimelineThumb(double fraction)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        var height = Math.Max(1d, TimelineTrack.ActualHeight - 42);
        var y = 30 + height * fraction;
        Canvas.SetTop(TimelineThumb, y);
    }

    private void ShowTimelineBubble(double fraction)
    {
        var y = 30 + Math.Max(1d, TimelineTrack.ActualHeight - 42) * Math.Clamp(fraction, 0, 1);
        Canvas.SetTop(TimelineBubble, Math.Clamp(y - 14, 0,
            Math.Max(0, TimelineTrack.ActualHeight - 30)));
        TimelineValue.Text = TimelineLabel(fraction);
        TimelineBubble.Visibility = Visibility.Visible;
    }

    private void RenderTimelineMarkers()
    {
        if (TimelineTrack.ActualHeight < 80) return;
        TimelineMarks.Children.Clear();
        void Mark(double fraction, string label, bool big)
        {
            var top = 30 + Math.Clamp(fraction, 0, 1) *
                Math.Max(1d, TimelineTrack.ActualHeight - 42);
            var dash = new Border
            {
                Width = big ? 9 : 4,
                Height = big ? 2 : 1,
                Background = new SolidColorBrush(ColorHelper.FromArgb(
                    255, big ? (byte)156 : (byte)105,
                    big ? (byte)161 : (byte)110,
                    big ? (byte)167 : (byte)116)),
                CornerRadius = new CornerRadius(1)
            };
            Canvas.SetLeft(dash, 39);
            Canvas.SetTop(dash, top);
            TimelineMarks.Children.Add(dash);
            if (!big) return;
            var text = new TextBlock
            {
                Text = label, FontSize = 10,
                Foreground = new SolidColorBrush(Colors.LightGray),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(text, 18);
            Canvas.SetTop(text, Math.Clamp(top - 17, 0,
                Math.Max(0, TimelineTrack.ActualHeight - 20)));
            TimelineMarks.Children.Add(text);
        }

        if (TimelineUsesDate && _matchedCount > 0 && _railMaxTicks >= _railMinTicks)
        {
            var days = TimeSpan.FromTicks(_railMaxTicks - _railMinTicks).TotalDays;
            var count = Math.Clamp((int)(TimelineTrack.ActualHeight / 65), 2, 12);
            var format = days < 370 ? "dd.MM" : days < 3650 ? "MM.yy" : "yyyy";
            if (_railMaxTicks == _railMinTicks) Mark(0, TimelineLabel(0, "dd.MM"), true);
            else for (var i = 0; i <= count; i++)
                Mark(i / (double)count, TimelineLabel(i / (double)count, format), true);
            TimelineRange.Text = DateRailPolicy.Days[_railZoom] == 0 ? "Całość" : $"{DateRailPolicy.Days[_railZoom]} d";
        }
        else if (_sortKey.StartsWith("rating", StringComparison.Ordinal))
        {
            TimelineRange.Text = "";
            for (var i = 0; i <= 5; i++)
                Mark(i / 5d,
                    (_sortKey.EndsWith("-asc", StringComparison.Ordinal) ? i : 5 - i) + "★", true);
        }
        else
        {
            TimelineRange.Text = "";
            Mark(0, TimelineLabel(0), true);
            Mark(1, TimelineLabel(1), true);
        }
    }

    private ScrollViewer? CurrentGalleryScroll()
        => _layoutKey == "river" ? _riverScroll : _squareScroll;

    private void ResetGalleryScroll()
    {
        // A new search, sort, folder or timeline seek has a new absolute origin.
        var version = _queryVersion;
        _uiDispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_isReady || version != _queryVersion) return;
            CurrentGalleryScroll()?.ChangeView(null, 0, null, true);
            _lastGalleryOffset = 0;
            _suppressScrollPaging = false;
            UpdateTimelinePosition();
        });
    }

    private async Task RestoreGalleryScrollAsync(ScrollAnchor? anchor, double fallbackOffset, int version)
    {
        var scroll = CurrentGalleryScroll();
        if (scroll is null || version != _queryVersion) return;
        var layout = _layoutKey;
        var input = _scrollInputVersion;
        var seekVersion = _timelineSeekVersion;
        // Keep paging suppressed until the virtualized panel has committed
        // its new extent. Retry only while no new physical wheel input occurs.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (!_isReady || version != _queryVersion || seekVersion != _timelineSeekVersion ||
                layout != _layoutKey || !ReferenceEquals(scroll, CurrentGalleryScroll()) ||
                (attempt > 0 && input != _scrollInputVersion)) return;
            scroll.UpdateLayout();
            var target = ResolveScrollAnchor(anchor) ?? fallbackOffset;
            if (anchor is { } saved && TryGetAnchorContainer(saved.MediaId, out var container) &&
                TryGetContainerTop(container, scroll, out var top))
                target = scroll.VerticalOffset + top + saved.OffsetWithinBand;
            target = Math.Clamp(target, 0, scroll.ScrollableHeight);
            if (Math.Abs(scroll.VerticalOffset - target) <= 0.75)
            {
                _lastGalleryOffset = scroll.VerticalOffset;
                if (attempt > 0) return;
                // The first synchronous layout can still report the old extent.
                await Task.Delay(18);
                continue;
            }
            scroll.ChangeView(null, target, null, true);
            await Task.Delay(18);
        }
        if (version == _queryVersion && ReferenceEquals(scroll, CurrentGalleryScroll()))
            _lastGalleryOffset = scroll.VerticalOffset;
    }

    private bool TryGetAnchorContainer(long mediaId, out FrameworkElement container)
    {
        object? item = _layoutKey == "river"
            ? _riverRows.FirstOrDefault(band => band.Tiles.Any(tile => tile.Media.Entry.Id == mediaId))
            : _rows.FirstOrDefault(row => row.Entry.Id == mediaId);
        var list = _layoutKey == "river" ? (ListViewBase)RiverItems : MediaItems;
        if (item is not null && list.ContainerFromItem(item) is FrameworkElement element)
        {
            container = element;
            return true;
        }
        container = null!;
        return false;
    }

    private static bool TryGetContainerTop(FrameworkElement container, ScrollViewer scroll, out double top)
    {
        try
        {
            top = container.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            return double.IsFinite(top) && container.ActualHeight > 0;
        }
        catch (Exception) { top = 0; return false; }
    }

    private ScrollAnchor? CaptureRealizedAnchor(ScrollViewer scroll)
    {
        var list = _layoutKey == "river" ? (ListViewBase)RiverItems : MediaItems;
        var count = _layoutKey == "river" ? _riverRows.Count : _rows.Count;
        ScrollAnchor? best = null;
        var bestTop = double.MaxValue;
        for (var i = 0; i < count; i++)
        {
            if (list.ContainerFromIndex(i) is not FrameworkElement container ||
                !TryGetContainerTop(container, scroll, out var top) ||
                top + container.ActualHeight <= 0 || top >= scroll.ViewportHeight ||
                top >= bestTop) continue;
            var id = _layoutKey == "river" ? _riverRows[i].Tiles[0].Media.Entry.Id : _rows[i].Entry.Id;
            best = new ScrollAnchor(id, -top);
            bestTop = top;
        }
        return best;
    }

    private readonly record struct ScrollAnchor(long MediaId, double OffsetWithinBand);

    private (double Height, int Columns) SquareGeometry()
    {
        var grid = MediaItems.ItemsPanelRoot as ItemsWrapGrid;
        var width = grid?.ItemWidth > 0 ? grid.ItemWidth : 260d;
        var height = grid?.ItemHeight > 0 ? grid.ItemHeight : 260d;
        var columns = Math.Max(1, (int)Math.Floor(
            Math.Max(width, MediaItems.ActualWidth - 16) / width));
        return (height, columns);
    }

    private ScrollAnchor? CaptureScrollAnchor(double scrollOffset)
    {
        if (_rows.Count == 0) return null;
        if (CurrentGalleryScroll() is { } scroll && CaptureRealizedAnchor(scroll) is { } realized)
            return realized;
        if (_layoutKey != "river")
        {
            var (height, columns) = SquareGeometry();
            var line = (int)Math.Floor(Math.Max(0, scrollOffset) / height);
            var index = Math.Clamp(line * columns, 0, _rows.Count - 1);
            return new ScrollAnchor(_rows[index].Entry.Id,
                Math.Max(0, scrollOffset - line * height));
        }

        var top = 0d;
        foreach (var band in _riverRows)
        {
            var height = band.CanvasHeight + 4 +
                (string.IsNullOrEmpty(band.Header) ? 0 : 26);
            if (top + height >= scrollOffset && band.Tiles.Count > 0)
                return new ScrollAnchor(band.Tiles[0].Media.Entry.Id,
                    Math.Max(0, scrollOffset - top));
            top += height;
        }
        var last = _rows[^1];
        return new ScrollAnchor(last.Entry.Id, 0);
    }

    private double? ResolveScrollAnchor(ScrollAnchor? anchor)
    {
        if (anchor is null) return null;
        if (_layoutKey != "river")
        {
            var index = -1;
            for (var i = 0; i < _rows.Count; i++)
                if (_rows[i].Entry.Id == anchor.Value.MediaId)
                {
                    index = i;
                    break;
                }
            if (index < 0) return null;
            var (height, columns) = SquareGeometry();
            return index / columns * height + anchor.Value.OffsetWithinBand;
        }
        var top = 0d;
        foreach (var band in _riverRows)
        {
            if (band.Tiles.Any(tile => tile.Media.Entry.Id == anchor.Value.MediaId))
                return top + anchor.Value.OffsetWithinBand;
            top += band.CanvasHeight + 4 +
                (string.IsNullOrEmpty(band.Header) ? 0 : 26);
        }
        return null;
    }

    // Used only when an anchor unexpectedly disappears (for example after
    // another concurrent filter refresh). Normal paging uses media identity.
    private double ApproximateTopHeight(int count)
    {
        if (count <= 0) return 0;
        if (_layoutKey != "river")
        {
            var (height, columns) = SquareGeometry();
            return Math.Ceiling(count / (double)columns) * height;
        }
        var result = 0d;
        var remaining = count;
        foreach (var band in _riverRows)
        {
            if (remaining <= 0) break;
            if (band.Tiles.Count == 0) continue;
            var taken = Math.Min(remaining, band.Tiles.Count);
            result += taken / (double)band.Tiles.Count *
                (band.CanvasHeight + 4 +
                 (string.IsNullOrWhiteSpace(band.Header) ? 0 : 26));
            remaining -= taken;
        }
        return result;
    }

    private async Task AppendMoreAsync()
    {
        if (_loadingMore || _loadingPage || !_isReady || _appliedContext is not { } context) return;
        var next = _windowStartOffset + _rows.Count;
        if (next >= _matchedCount) return;

        var version = _queryVersion;
        var timeline = _timelineSeekVersion;
        _loadingMore = true;
        try
        {
            var items = await _database.GetPageAsync(next, PageSize,
                context.FavoritesOnly, context.Search,
                sourceId: context.SourceId, folderPath: context.FolderPath,
                sortKey: context.SortKey);
            if (version != _queryVersion || timeline != _timelineSeekVersion || items.Count == 0) return;

            // Capture AFTER the SQLite await, immediately before mutating.
            var oldOffset = CurrentGalleryScroll()?.VerticalOffset ?? 0;
            var anchor = CaptureScrollAnchor(oldOffset);
            var prune = Math.Min(_rows.Count,
                GalleryWindowPolicy.TrimExcess(_rows.Count, items.Count));
            var anchorIndex = anchor is { } saved
                ? _rows.ToList().FindIndex(row => row.Entry.Id == saved.MediaId) : -1;
            // User may have reversed direction during the query. Do not evict
            // the item currently being viewed; discard this prefetch instead.
            if (prune > 0 && (anchorIndex < prune || anchorIndex < 0))
            {
                _pagingBoundaryArmed = true;
                return;
            }

            var removedHeight = ApproximateTopHeight(prune);
            var needsRestore = prune > 0 || _riverReflowPending;
            _suppressScrollPaging = true;
            foreach (var item in items) _rows.Add(new MediaRow(item));
            for (var i = 0; i < prune; i++)
            {
                var evicted = _rows[0];
                _rows.RemoveAt(0);
                evicted.ReleaseThumbnail();
            }
            _windowStartOffset += prune;
            await RebuildRiverAsync();
            if (needsRestore)
                await RestoreGalleryScrollAsync(anchor, Math.Max(0, oldOffset - removedHeight), version);
            if (version != _queryVersion || timeline != _timelineSeekVersion) return;
            UpdateGalleryProgress();
            ScheduleDimensionProbe();
            // The first upcoming tiles get a small head start; the native
            // virtualization still drives actual visible thumbnail requests.
            foreach (var row in _rows.Skip(_rows.Count - items.Count).Take(16))
                row.EnsureThumbnail(_thumbnailCache, _uiDispatcher);
        }
        catch (Exception ex)
        {
            if (version == _queryVersion) OperationStatus.Text = "Błąd wczytywania kolejnych mediów: " + ex.Message;
        }
        finally
        {
            _loadingMore = false;
            if (version == _queryVersion && timeline == _timelineSeekVersion)
            {
                _lastGalleryOffset = CurrentGalleryScroll()?.VerticalOffset ?? 0;
                _suppressScrollPaging = false;
            }
        }
    }

    private async Task PrependEarlierAsync()
    {
        if (_loadingMore || _loadingPage || !_isReady || _windowStartOffset <= 0 ||
            _appliedContext is not { } context) return;

        var version = _queryVersion;
        var timeline = _timelineSeekVersion;
        var previous = GalleryWindowPolicy.PreviousBatchOffset(_windowStartOffset);
        var count = _windowStartOffset - previous;
        if (count == 0) return;

        _loadingMore = true;
        try
        {
            var items = await _database.GetPageAsync(previous, count,
                context.FavoritesOnly, context.Search,
                sourceId: context.SourceId, folderPath: context.FolderPath,
                sortKey: context.SortKey);
            if (version != _queryVersion || timeline != _timelineSeekVersion || items.Count != count) return;

            var oldOffset = CurrentGalleryScroll()?.VerticalOffset ?? 0;
            var anchor = CaptureScrollAnchor(oldOffset);
            var prune = Math.Min(_rows.Count,
                GalleryWindowPolicy.TrimTailExcess(_rows.Count, items.Count));
            // If direction changed while fetching, don't evict the current
            // viewport. Add a conservative row margin for wide layouts.
            var scroll = CurrentGalleryScroll();
            var visibleEnd = EstimateMediaIndexAtOffset(oldOffset + (scroll?.ViewportHeight ?? 0));
            var anchorIndex = anchor is { } saved
                ? _rows.ToList().FindIndex(row => row.Entry.Id == saved.MediaId) : -1;
            if (prune > 0 && (anchorIndex < 0 ||
                Math.Max(visibleEnd, anchorIndex) + 32 >= _rows.Count - prune))
            {
                _pagingBoundaryArmed = true;
                return;
            }

            _suppressScrollPaging = true;
            for (var i = items.Count - 1; i >= 0; i--)
                _rows.Insert(0, new MediaRow(items[i]));
            _windowStartOffset = previous;
            for (var i = 0; i < prune; i++)
            {
                var index = _rows.Count - 1;
                var evicted = _rows[index];
                _rows.RemoveAt(index);
                evicted.ReleaseThumbnail();
            }

            await RebuildRiverAsync();
            var insertedHeight = ApproximateTopHeight(items.Count);
            await RestoreGalleryScrollAsync(anchor, oldOffset + insertedHeight, version);
            if (version != _queryVersion || timeline != _timelineSeekVersion) return;
            UpdateGalleryProgress();
            ScheduleDimensionProbe();
            foreach (var row in _rows.Take(items.Count).TakeLast(16))
                row.EnsureThumbnail(_thumbnailCache, _uiDispatcher);
        }
        catch (Exception ex)
        {
            if (version == _queryVersion) OperationStatus.Text = "Błąd wczytywania poprzednich mediów: " + ex.Message;
        }
        finally
        {
            _loadingMore = false;
            if (version == _queryVersion && timeline == _timelineSeekVersion)
            {
                _lastGalleryOffset = CurrentGalleryScroll()?.VerticalOffset ?? 0;
                _suppressScrollPaging = false;
            }
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer) return viewer;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var result = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (result is not null) return result;
        }
        return null;
    }

    private void MediaItems_Loaded(object sender, RoutedEventArgs e)
    {
        TrackScroll(sender as DependencyObject);
        MediaItems.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(GalleryWheel_PointerWheelChanged), true);
        UpdateSquareTileWidth(MediaItems.ActualWidth);
    }

    private void MediaItems_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateSquareTileWidth(e.NewSize.Width);

    private void UpdateSquareTileWidth(double width)
    {
        if (MediaItems.ItemsPanelRoot is not ItemsWrapGrid grid || width < 180) return;
        var available = Math.Max(180, width - 16);
        var count = Math.Max(1, (int)Math.Floor(available / 260));
        grid.ItemWidth = Math.Floor(available / count);
        grid.ItemHeight = grid.ItemWidth;
    }
    private void RiverItems_Loaded(object sender, RoutedEventArgs e)
    {
        TrackScroll(sender as DependencyObject);
        RiverItems.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(GalleryWheel_PointerWheelChanged), true);
    }

    private async void GalleryWheel_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        ++_scrollInputVersion;
        _lastGalleryMovement = Environment.TickCount64;
        if (_loadingMore || _loadingPage || _timelineDragging || _suppressScrollPaging) return;
        var scroll = CurrentGalleryScroll();
        if (scroll is null || sender is not UIElement element) return;
        var delta = e.GetCurrentPoint(element).Properties.MouseWheelDelta;
        if (delta == 0) return;
        _pagingBoundaryArmed = true;
        // A wheel gesture at the very edge may not raise ViewChanged at all.
        await TryPrefetchAsync(scroll, delta < 0 ? 1 : -1);
    }

    private void TrackScroll(DependencyObject? root)
    {
        if (root is null) return;
        var scroll = FindScrollViewer(root);
        if (scroll is null) return;
        if (ReferenceEquals(root, MediaItems)) _squareScroll = scroll;
        if (ReferenceEquals(root, RiverItems)) _riverScroll = scroll;
        if (_trackedGalleryScrolls.Add(scroll))
            scroll.ViewChanged += GalleryScroll_ViewChanged;
    }

    private async void GalleryScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll || !ReferenceEquals(scroll, CurrentGalleryScroll())) return;
        var delta = scroll.VerticalOffset - _lastGalleryOffset;
        _lastGalleryOffset = scroll.VerticalOffset;
        if (_loadingPage || _suppressScrollPaging || _timelineDragging) return;
        if (Math.Abs(delta) > 0.5)
            _lastGalleryMovement = Environment.TickCount64;
        UpdateTimelinePosition();
        if (_loadingMore || Math.Abs(delta) <= 0.5) return;
        // A gesture or intermediate scroll can prefetch before reaching an edge.
        // Programmatic restore is suppressed; direction prevents ping-pong.
        if (e.IsIntermediate || GalleryWindowPolicy.PrefetchDirection(scroll.VerticalOffset,
            scroll.ExtentHeight, scroll.ViewportHeight, Math.Sign(delta),
            _windowStartOffset > 0, _windowStartOffset + _rows.Count < _matchedCount) == 0)
            _pagingBoundaryArmed = true;
        await TryPrefetchAsync(scroll, Math.Sign(delta));
    }

    private async Task TryPrefetchAsync(ScrollViewer scroll, int direction)
    {
        if (!_pagingBoundaryArmed || !_isReady || _loadingPage || _loadingMore ||
            _suppressScrollPaging || _timelineDragging) return;
        var action = GalleryWindowPolicy.PrefetchDirection(scroll.VerticalOffset,
            scroll.ExtentHeight, scroll.ViewportHeight, direction,
            _windowStartOffset > 0, _windowStartOffset + _rows.Count < _matchedCount);
        if (action == 0) return;
        _pagingBoundaryArmed = false;
        if (action > 0) await AppendMoreAsync();
        else await PrependEarlierAsync();
    }

    private void UpdateSortCaption()
    {
        var last = _sortKey.LastIndexOf('-');
        var field = last < 0 ? "modified" : _sortKey[..last];
        var direction = _sortKey.EndsWith("-asc", StringComparison.Ordinal) ? "↑" : "↓";
        var label = field switch
        {
            "created" => "Utworzenie",
            "name" => "Nazwa",
            "rating" => "Klasyfikacja",
            "favorites" => "Ulubione",
            _ => "Modyfikacja"
        };
        SortButton.Content = $"{label} {direction}";
    }

    private async Task ApplySortAsync(string field, string direction)
    {
        if (!_isReady) return;
        _sortKey = field + "-" + direction;
        UpdateSortCaption();
        try
        {
            await _database.SetViewPreferenceAsync(CurrentViewKey(), _sortKey, _layoutKey);
            await LoadPageAsync();
        }
        catch (Exception ex)
        {
            if (_isReady) OperationStatus.Text = "Błąd zapisu sortowania: " + ex.Message;
        }
    }

    private async void SortField_Click(object sender, RoutedEventArgs e)
    {
        if (_applyingPreferences || sender is not MenuFlyoutItem chosen) return;
        var field = chosen.Tag?.ToString() ?? "modified";
        var direction = _sortKey.EndsWith("-asc", StringComparison.Ordinal) ? "asc" : "desc";
        await ApplySortAsync(field, direction);
    }

    private async void SortDirection_Click(object sender, RoutedEventArgs e)
    {
        if (_applyingPreferences || sender is not MenuFlyoutItem chosen) return;
        var direction = chosen.Tag?.ToString() ?? "desc";
        var last = _sortKey.LastIndexOf('-');
        var field = last >= 0 ? _sortKey[..last] : "modified";
        await ApplySortAsync(field, direction);
    }

    private void TitleFavorites_Click(object sender, RoutedEventArgs e)
        => FavoritesOnly.IsChecked = FavoritesOnly.IsChecked != true;

    private async void ViewModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _applyingPreferences ||
            ViewModeBox.SelectedItem is not ComboBoxItem chosen) return;
        _layoutKey = chosen.Tag?.ToString() ?? "square";
        ApplyLayoutMode();
        _lastGalleryOffset = CurrentGalleryScroll()?.VerticalOffset ?? 0;
        try
        {
            await _database.SetViewPreferenceAsync(CurrentViewKey(), _sortKey, _layoutKey);
            await RebuildRiverAsync();
            ScheduleDimensionProbe();
        }
        catch (Exception ex)
        {
            if (_isReady) OperationStatus.Text = "Błąd zapisu układu: " + ex.Message;
        }
    }

    private double TimelineFractionFromPointer(PointerRoutedEventArgs e)
    {
        var y = e.GetCurrentPoint(TimelineTrack).Position.Y;
        return Math.Clamp((y - 30) / Math.Max(1, TimelineTrack.ActualHeight - 42), 0, 1);
    }

    private void TimelineTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isReady) return;
        UpdateTimelinePosition();
        RenderTimelineMarkers();
    }

    private void TimelineTrack_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _railHovering = true;
        _railHoverFraction = TimelineFractionFromPointer(e);
        if (_isReady && _matchedCount > 0) ShowTimelineBubble(_railHoverFraction);
    }

    private void TimelineTrack_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _railHovering = false;
        if (!_timelineDragging) TimelineBubble.Visibility = Visibility.Collapsed;
    }

    private void TimelineTrack_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isReady || _matchedCount <= 0 || _loadingPage) return;
        _timelineDragging = TimelineTrack.CapturePointer(e.Pointer);
        if (!_timelineDragging) return;
        _timelineDragFraction = TimelineFractionFromPointer(e);
        MoveTimelineThumb(_timelineDragFraction);
        ShowTimelineBubble(_timelineDragFraction);
        e.Handled = true;
    }

    private void TimelineTrack_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isReady || _matchedCount <= 0) return;
        var fraction = TimelineFractionFromPointer(e);
        _railHoverFraction = fraction;
        ShowTimelineBubble(fraction);
        if (!_timelineDragging) return;
        _timelineDragFraction = fraction;
        MoveTimelineThumb(fraction);
        e.Handled = true;
    }

    private async void TimelineTrack_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_timelineDragging) return;
        _timelineDragFraction = TimelineFractionFromPointer(e);
        _timelineDragging = false;
        TimelineTrack.ReleasePointerCapture(e.Pointer);
        MoveTimelineThumb(_timelineDragFraction);
        ShowTimelineBubble(_timelineDragFraction);
        e.Handled = true;
        await SeekTimelineAsync(_timelineDragFraction);
    }

    private void TimelineTrack_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_timelineDragging) return; // normal release is handled independently
        _timelineDragging = false;
        TimelineBubble.Visibility = Visibility.Collapsed;
        UpdateTimelinePosition();
    }

    private async void TimelineTrack_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(TimelineTrack).Properties.MouseWheelDelta;
        if (!_isReady || delta == 0 || _matchedCount <= 0 || _timelineDragging) return;
        e.Handled = true;
        if ((e.KeyModifiers & Windows.System.VirtualKeyModifiers.Control) != 0 && TimelineUsesDate)
        {
            _railZoom = Math.Clamp(_railZoom + (delta > 0 ? -1 : 1), 0, DateRailPolicy.Days.Length - 1);
            FollowRail(VisibleDateTicks(), reset: true);
            RenderTimelineMarkers();
            UpdateTimelinePosition();
            ShowTimelineBubble(TimelineFractionFromPointer(e));
            return;
        }
        // Each physical detent advances one visual row, never one database page.
        _railWheelSteps = Math.Clamp(_railWheelSteps +
            (delta > 0 ? -1 : 1) * Math.Max(1, Math.Abs(delta) / 120), -40, 40);
        if (_railWheelBusy) return;
        _railWheelBusy = true;
        var version = _queryVersion;
        var seekVersion = _timelineSeekVersion;
        var waitSince = Environment.TickCount64;
        try
        {
            while (_isReady && _railWheelSteps != 0 && version == _queryVersion && seekVersion == _timelineSeekVersion)
            {
                if (_loadingPage || _timelineDragging) break;
                if (_loadingMore || _suppressScrollPaging)
                {
                    if (Environment.TickCount64 - waitSince > 1500) break;
                    await Task.Delay(30); continue;
                }
                waitSince = Environment.TickCount64;
                var direction = Math.Sign(_railWheelSteps);
                _railWheelSteps -= direction;
                var scroll = CurrentGalleryScroll();
                if (scroll is null) break;
                ++_scrollInputVersion;
                _lastGalleryMovement = Environment.TickCount64;
                var step = _layoutKey == "river" ? RiverRowPolicy.Height + 4 : SquareGeometry().Height;
                var target = scroll.VerticalOffset + direction * step;
                if (direction > 0 && target > scroll.ScrollableHeight &&
                    _windowStartOffset + _rows.Count < _matchedCount)
                    await AppendMoreAsync();
                else if (direction < 0 && target < 0 && _windowStartOffset > 0)
                    await PrependEarlierAsync();
                if (version != _queryVersion || seekVersion != _timelineSeekVersion || !_isReady) break;
                scroll = CurrentGalleryScroll();
                if (scroll is null) break;
                target = Math.Clamp(scroll.VerticalOffset + direction * step, 0, scroll.ScrollableHeight);
                scroll.ChangeView(null, target, null, true);
                _pagingBoundaryArmed = true;
                UpdateTimelinePosition();
                await Task.Delay(20);
            }
        }
        finally { _railWheelBusy = false; _railWheelSteps = 0; }
    }

    private async Task SeekTimelineAsync(double fraction)
    {
        if (!_isReady || _loadingPage || _matchedCount <= 0 || _appliedContext is not { } context)
        {
            UpdateTimelinePosition();
            return;
        }
        var queryVersion = _queryVersion;
        var ticket = ++_timelineSeekVersion;
        _suppressScrollPaging = true;
        _pagingBoundaryArmed = false;
        try
        {
            long target;
            if (TimelineUsesDate && _railMaxTicks >= _railMinTicks)
            {
                var date = DateForFraction(fraction);
                target = await _database.GetOffsetForDateAsync(date,
                    ascending: context.SortKey.EndsWith("-asc", StringComparison.Ordinal),
                    creationDate: context.SortKey.StartsWith("created", StringComparison.Ordinal),
                    sourceId: context.SourceId, favoritesOnly: context.FavoritesOnly,
                    search: context.Search, folderPath: context.FolderPath);
            }
            else target = (long)Math.Round((_matchedCount - 1) * fraction);

            if (ticket != _timelineSeekVersion || queryVersion != _queryVersion) return;
            target = Math.Clamp(target, 0, _matchedCount - 1);
            var local = target - _windowStartOffset;
            // Do not discard thumbnails or teleport to a page boundary if the
            // requested media is already in memory with enough following rows.
            if (local >= 0 && local < _rows.Count &&
                (local < _rows.Count - 32 || _windowStartOffset + _rows.Count >= _matchedCount))
            {
                var anchor = new ScrollAnchor(_rows[(int)local].Entry.Id, 0);
                await RestoreGalleryScrollAsync(anchor, ResolveScrollAnchor(anchor) ?? 0, queryVersion);
                if (ticket == _timelineSeekVersion && queryVersion == _queryVersion)
                {
                    _suppressScrollPaging = false;
                    _pagingBoundaryArmed = true;
                    UpdateTimelinePosition();
                }
            }
            else await LoadPageAsync((int)Math.Min(int.MaxValue, target));
        }
        catch (Exception ex)
        {
            if (ticket != _timelineSeekVersion || queryVersion != _queryVersion) return;
            OperationStatus.Text = "Błąd przejścia do daty: " + ex.Message;
            GalleryLoadingOverlay.Visibility = Visibility.Collapsed;
            _suppressScrollPaging = false;
            _pagingBoundaryArmed = true;
        }
    }

    private void SidebarGrip_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _resizingSidebar = true;
        SidebarGrip.CapturePointer(e.Pointer);
    }

    private void SidebarGrip_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_resizingSidebar) return;
        var x = e.GetCurrentPoint(LayoutRoot).Position.X;
        SidebarColumn.Width = new GridLength(Math.Clamp(x, 200, 500));
    }

    private void SidebarGrip_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _resizingSidebar = false;
        SidebarGrip.ReleasePointerCapture(e.Pointer);
    }

    private async Task RegisterLocationAsync(string path)
    {
        if (!_isReady || _activeOperation is not null || _registeringLocation) return;
        // Expanding a root can replace old source IDs with shortcuts; do not
        // invalidate the captured source context of an open viewer.
        if (_openViewers.Count > 0)
        {
            OperationStatus.Text = "Zamknij okna podglądu przed zmianą lokalizacji.";
            return;
        }
        _registeringLocation = true;
        try
        {
            await PauseAutoCheckAsync();
            await RegisterLocationCoreAsync(path);
        }
        finally { _registeringLocation = false; }
    }

    private async Task RegisterLocationCoreAsync(string path)
    {
        var registered = await Task.Run(() => _database.RegisterLocationAsync(path));
        if (!_isReady) return;
        _selectedSourceId = registered.SourceId;
        _selectedFolderPath = registered.IsShortcut ? registered.FolderPath : null;
        _currentPage = 0;
        SourcePath.Text = "";
        await ReloadSourcesAsync();
        await LoadSavedViewAsync();
        await LoadPageAsync();
        OperationStatus.Text = registered.IsShortcut
            ? "Dodano skrót podfolderu bez ponownego indeksowania. Rozwiń źródło po lewej stronie."
            : registered.IsNew
                ? "Lokalizacja dodana. Automatyczne indeksowanie ją wykryje; możesz też uruchomić skan ręcznie."
                : "Ten folder jest już w bibliotece.";
    }

    private async void AddSource_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _activeOperation is not null) return;
        try
        {
            await RegisterLocationAsync(SourcePath.Text.Trim());
        }
        catch (Exception ex)
        {
            OperationStatus.Text = "Błąd dodawania lokalizacji: " + ex.Message;
        }
    }

    private async void BrowseSource_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _activeOperation is not null) return;
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            await RegisterLocationAsync(folder.Path);
        }
        catch (Exception ex)
        {
            OperationStatus.Text = "Nie udało się wybrać folderu: " + ex.Message;
        }
    }

    private async void AddDrive_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _activeOperation is not null || _registeringLocation) return;
        try
        {
            var drives = await Task.Run(() => DriveInfo.GetDrives()
                .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network)
                .Select(d => d.Name).OrderBy(n => n).ToArray());
            if (!_isReady || _activeOperation is not null) return;
            var menu = new MenuFlyout();
            foreach (var root in drives)
            {
                var item = new MenuFlyoutItem { Text = root };
                item.Click += async (_, _) =>
                {
                    try { await RegisterLocationAsync(root); }
                    catch (Exception ex) { if (_isReady) OperationStatus.Text = "Błąd dodawania dysku: " + ex.Message; }
                };
                menu.Items.Add(item);
            }
            if (drives.Length == 0)
                menu.Items.Add(new MenuFlyoutItem { Text = "Brak dostępnych dysków", IsEnabled = false });
            menu.ShowAt(AddDriveButton);
        }
        catch (Exception ex)
        {
            if (_isReady) OperationStatus.Text = "Błąd odczytu dysków: " + ex.Message;
        }
    }

    private async void FolderToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _registeringLocation || sender is not Button { Tag: FolderNodeRow folder })
            return;
        if (!_expandedFolders.Add(folder.ExpansionKey))
            _expandedFolders.Remove(folder.ExpansionKey);
        try { await ReloadFolderTreeAsync(); }
        catch (Exception ex)
        {
            if (_isReady) OperationStatus.Text = "Błąd drzewa folderów: " + ex.Message;
        }
    }

    private void FolderRow_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (!_isReady || sender is not FrameworkElement { DataContext: FolderNodeRow row } element)
            return;
        e.Handled = true;
        var source = _sources.FirstOrDefault(x => x.Source.Id == row.SourceId)?.Source;
        if (source is null) return;

        var pinned = _folderRows.Any(x => x.IsShortcut && x.SourceId == row.SourceId &&
            string.Equals(x.Path, row.Path, StringComparison.OrdinalIgnoreCase));
        var menu = new MenuFlyout();
        var pin = new MenuFlyoutItem { Text = "Przypnij (utwórz skrót)", IsEnabled = !pinned };
        pin.Click += async (_, _) => await ChangeShortcutAsync(row, true);
        menu.Items.Add(pin);
        var unpin = new MenuFlyoutItem { Text = "Usuń skrót", IsEnabled = pinned };
        unpin.Click += async (_, _) => await ChangeShortcutAsync(row, false);
        menu.Items.Add(unpin);
        // Only a registered root can be unregistered. A descendant or shortcut
        // is navigation, not a separately indexed source.
        if (row.IsRoot)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var remove = new MenuFlyoutItem { Text = "Usuń lokalizację" };
            remove.Click += async (_, _) => await RemoveLocationAsync(source);
            menu.Items.Add(remove);
        }
        menu.ShowAt(element);
    }

    private async Task ChangeShortcutAsync(FolderNodeRow row, bool pin)
    {
        if (!_isReady || _registeringLocation || _nasSettingsBusy || _autoUiRefreshActive) return;
        _registeringLocation = true;
        try
        {
            if (pin)
                await Task.Run(() => _database.PinShortcutAsync(row.SourceId, row.Path));
            else
            {
                await Task.Run(() => _database.RemoveShortcutAsync(row.SourceId, row.Path));
                var prefix = $"{row.SourceId}|{row.Path}|";
                _expandedFolders.RemoveWhere(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            }
            if (!_isReady) return;
            await ReloadFolderTreeAsync();
            OperationStatus.Text = pin ? "Przypięto skrót bez ponownego indeksowania."
                : "Usunięto tylko skrót. Lokalizacja i zdjęcia pozostają w bibliotece.";
        }
        catch (Exception ex)
        {
            if (_isReady) OperationStatus.Text = "Błąd skrótu: " + ex.Message;
        }
        finally { _registeringLocation = false; }
    }

    private async Task RemoveLocationAsync(LibrarySource source)
    {
        if (!_isReady || _registeringLocation || _nasSettingsBusy || _autoUiRefreshActive ||
            _autoTransition || _manualScanActive || _activeOperation is not null ||
            _favoriteBusy || _loadingPage || _loadingMore || _openViewers.Count > 0)
        {
            if (_isReady) OperationStatus.Text = "Zakończ bieżącą operację i zamknij podglądy przed usunięciem lokalizacji.";
            return;
        }
        _registeringLocation = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = LayoutRoot.XamlRoot,
                Title = "Usunąć lokalizację z biblioteki?",
                Content = source.Root + "\n\nUsunięty zostanie lokalny indeks tej lokalizacji, jej skróty i powiązanie NAS. " +
                    "Przed usunięciem powstanie kopia bazy SQLite. Lokalne ulubione pozostaną w kopii, ale znikną z aktywnej biblioteki. Oryginalne zdjęcia, filmy, metadane plików " +
                    "i dane workera na NAS pozostaną nietknięte.",
                PrimaryButtonText = "Usuń lokalizację",
                CloseButtonText = "Anuluj",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !_isReady) return;
            await PauseAutoCheckAsync();
            if (!_isReady) return;
            _dimensionProbeCancellation?.Cancel();
            await Task.Run(() => _database.RemoveSourceAsync(source.Id));
            _expandedFolders.RemoveWhere(key => key.StartsWith($"{source.Id}|", StringComparison.OrdinalIgnoreCase));
            string? warning = null;
            if (_nasMappings.Remove(source.Id))
            {
                try { NasWorkerPreferences.Save(_nasMappings); }
                catch (Exception ex) { warning = " Nie udało się zapisać ustawień NAS: " + ex.Message; }
                _autoIndexTimer.Interval = TimeSpan.FromSeconds(_nasMappings.Count > 0 ? 2 : 5);
            }
            // Stop watching deleted roots; the next check recreates watchers for remaining sources.
            await Task.Run(_autoMonitor.Dispose);
            if (!_isReady) return;
            _selectedMedia = null;
            if (_selectedSourceId == source.Id)
            {
                _selectedSourceId = null;
                _selectedFolderPath = null;
                _currentPage = 0;
            }
            await ReloadSourcesAsync();
            await LoadSavedViewAsync();
            await LoadPageAsync();
            OperationStatus.Text = "Lokalizacja usunięta. Kopia SQLite: Backups/RemovedLocations. Pliki na dysku pozostały." + warning;
        }
        catch (Exception ex)
        {
            if (_isReady) OperationStatus.Text = "Błąd usuwania lokalizacji: " + ex.Message;
        }
        finally { _registeringLocation = false; }
    }

    private async Task LoadSelectedViewSafelyAsync()
    {
        try
        {
            await LoadSavedViewAsync();
            await LoadPageAsync();
        }
        catch (Exception ex)
        {
            if (_isReady) OperationStatus.Text = "Błąd wczytywania widoku: " + ex.Message;
        }
    }

    private async void SidebarFavorites_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        _selectedSourceId = null;
        _selectedFolderPath = null;
        _currentPage = 0;
        UpdateHeader();
        if (FavoritesOnly.IsChecked != true)
        {
            FavoritesOnly.IsChecked = true; // existing handler loads the view
            return;
        }
        await LoadSelectedViewSafelyAsync();
    }

    private async void AllSources_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        _selectedSourceId = null;
        _selectedFolderPath = null;
        _currentPage = 0;
        UpdateHeader();
        if (FavoritesOnly.IsChecked == true)
        {
            FavoritesOnly.IsChecked = false; // existing handler reloads the gallery
            return;
        }
        await LoadSelectedViewSafelyAsync();
    }

    private async void SourceItems_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (!_isReady || _registeringLocation || e.ClickedItem is not FolderNodeRow row) return;
        _selectedSourceId = row.SourceId;
        var root = _sources.FirstOrDefault(x => x.Source.Id == row.SourceId)?.Source.Root;
        _selectedFolderPath = row.IsRoot || string.Equals(root, row.Path, StringComparison.OrdinalIgnoreCase)
            ? null : row.Path;
        _currentPage = 0;
        UpdateHeader();
        await LoadSelectedViewSafelyAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _registeringLocation) return;
        try
        {
            await ReloadSourcesAsync();
            await LoadPageAsync();
            if (_isReady) OperationStatus.Text = "Widok odświeżony z indeksu SQLite; foldery nie były skanowane.";
        }
        catch (Exception ex)
        {
            if (_isReady) OperationStatus.Text = "Błąd odświeżania: " + ex.Message;
        }
    }

    private async void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        _currentPage = 0;
        await LoadPageAsync();
    }

    private async void FavoritesOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        _currentPage = 0;
        await LoadSelectedViewSafelyAsync();
    }

    private void MediaItems_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not MediaRow row) return;
        row.EnsureThumbnail(_thumbnailCache, _uiDispatcher);
    }

    private async void MediaItems_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is MediaRow row) await OpenMediaAsync(row);
    }

    private async Task OpenMediaAsync(MediaRow row)
    {
        if (!_isReady || _registeringLocation || _loadingPage || _appliedContext is not { } context) return;
        int index = _rows.IndexOf(row);
        if (index < 0) return;
        // Capture the actual loaded filter and absolute offset before any await.
        var offset = _windowStartOffset + (long)index;
        var media = row.Entry;
        _selectedMedia = media;
        try
        {
            DetailsName.Text = media.Name;
            DetailsPath.Text = media.FullPath;
            DetailsRating.Text = media.FileRating is int rating
                ? $"System.Rating: {rating} / 99"
                : "System.Rating: nieodczytany / niedostępny";
            FavoriteButton.Content = media.IsFavorite ? "Usuń z ulubionych" : "Dodaj do ulubionych";
            FavoriteButton.IsEnabled = !_favoriteBusy;
            var state = await _database.GetFavoriteWriteStateAsync(media.Id);
            if (!_isReady || _registeringLocation || _selectedMedia?.Id != media.Id) return;
            FavoriteStatus.Text = state.Pending
                ? "Zapis do pliku oczekuje: " + (state.Error ?? "niezsynchronizowany") : "";

            var viewer = new ViewerWindow(_database, _favorites, _thumbnailCache,
                context, () => _ = LoadPageAsync());
            _openViewers.Add(viewer);
            viewer.Closed += (_, _) => _openViewers.Remove(viewer);
            var maximize = WindowPlacementStore.IsMaximized(this);
            viewer.Activate();
            WindowPlacementStore.RestoreAndTrack(viewer, maximize);
            await viewer.OpenAtAsync(offset, media.Id);
        }
        catch (Exception ex)
        {
            if (_isReady) OperationStatus.Text = "Błąd otwierania pliku: " + ex.Message;
        }
    }

    private async void Favorite_Click(object sender, RoutedEventArgs e)
        => await ToggleFavoriteAsync();

    private async Task ToggleFavoriteAsync()
    {
        if (!_isReady || _registeringLocation || _favoriteBusy || _selectedMedia is not MediaEntry media ||
            _activeOperation is not null) return;
        _favoriteBusy = true;
        FavoriteButton.IsEnabled = false;
        ViewerFavoriteButton.IsEnabled = false;
        try
        {
            if (!_metadataWriteConfirmed)
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = LayoutRoot.XamlRoot,
                    Title = "Zapis klasyfikacji w pliku",
                    Content = "Ta operacja zapisze System.Rating w oryginalnym pliku, jeżeli format na to pozwala. " +
                              "Pierwsze testy wykonuj wyłącznie na KOPIACH mediów. Kontynuować?",
                    PrimaryButtonText = "Zapisz klasyfikację",
                    CloseButtonText = "Anuluj",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || !_isReady ||
                    _selectedMedia?.Id != media.Id) return;
                _metadataWriteConfirmed = true;
            }

            var latest = await _database.GetByIdAsync(media.Id);
            if (latest is null || !_isReady || _selectedMedia?.Id != media.Id) return;
            var result = await Task.Run(() => _favorites.SetFavoriteAsync(media.Id, !latest.IsFavorite));
            if (!_isReady) return;
            var updated = await _database.GetByIdAsync(media.Id);
            if (!_isReady) return;
            if (_selectedMedia?.Id == media.Id && updated is not null)
            {
                _selectedMedia = updated;
                FavoriteButton.Content = updated.IsFavorite ? "Usuń z ulubionych" : "Dodaj do ulubionych";
                FavoriteStatus.Text = result.StoredInFile
                    ? "Zapisano i zweryfikowano ocenę w pliku."
                    : "Ulubione zapisano tylko w SQLite. Plik: " + result.Error;
            }
            await LoadPageAsync();
            if (_isReady && _selectedMedia?.Id == media.Id && updated is not null)
                UpdateViewerAfterFavorite(updated, FavoriteStatus.Text);
        }
        catch (Exception ex)
        {
            if (!_isReady) return;
            FavoriteStatus.Text = "Błąd zmiany ulubionych: " + ex.Message;
            if (_viewerVisible) ViewerStatus.Text = FavoriteStatus.Text;
        }
        finally
        {
            _favoriteBusy = false;
            if (_isReady)
            {
                FavoriteButton.IsEnabled = _selectedMedia is not null;
                ViewerFavoriteButton.IsEnabled = _selectedMedia is not null;
            }
        }
    }

    private async Task PauseAutoCheckAsync()
    {
        var running = _autoCheckTask;
        _autoCheckCancellation?.Cancel();
        if (running is not null)
            try { await running; } catch (OperationCanceledException) { } catch (Exception) { }
    }

    private async void AutoIndex_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _autoTransition) return;
        _autoTransition = true;
        AutoIndexBox.IsEnabled = false;
        try
        {
            if (AutoIndexBox.IsChecked == true)
            {
                AutoScanDetail.Text = "Autoindeks: oczekuje na sprawdzenie";
                AutoIndexStatus.Text = "Auto: aktywne";
                _autoIndexTimer.Start();
            }
            else
            {
                _autoIndexTimer.Stop();
                await PauseAutoCheckAsync();
                await Task.Run(_autoMonitor.Dispose);
                if (_isReady) { AutoIndexStatus.Text = "Auto: wyłączone"; AutoScanDetail.Text = "Autoindeks: wyłączony"; }
            }
        }
        finally
        {
            _autoTransition = false;
            if (_isReady) AutoIndexBox.IsEnabled = true;
        }
    }

    private void RenderAutoActivity()
    {
        if (_autoActivity is not { } p) return;
        var now = Environment.TickCount64;
        var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, now - _autoStartedAt));
        var waiting = (now - _autoActivityAt) / 1000;
        AutoIndexStatus.Text = waiting >= 10 ? $"Auto: oczekiwanie {waiting}s" : $"Auto: {p.Scanned:N0}";
        AutoScanDetail.Text = $"Autoindeks · {p.Stage} · {p.Scanned:N0} sprawdzonych · {p.Changed:N0} zapisanych · {p.Errors:N0} błędów · {elapsed:hh\\:mm\\:ss} · {p.Path}";
        ToolTipService.SetToolTip(AutoScanDetail, AutoScanDetail.Text);
    }

    private void RefreshForegroundStatus()
    {
        if (!_isReady) return;
        var active = ForegroundMediaPriority.IsActive;
        ForegroundPriorityStatus.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (!active && AutoIndexBox.IsChecked == true && AutoIndexStatus.Text == "Auto: priorytet podglądu")
        {
            if (_autoCheckTask is not null) RenderAutoActivity();
            else AutoIndexStatus.Text = "Auto: aktywne";
        }
    }

    // Independent of the discovery timer. A long NAS/SMB check must not
    // prevent publishing an already committed change to the visible gallery.
    private async Task FlushAutomaticViewAsync()
    {
        if (!_isReady || _autoUiRefreshActive || _autoTransition || _nasSettingsBusy ||
            _manualScanActive || _registeringLocation || _loadingPage || _loadingMore ||
            _suppressScrollPaging || _timelineDragging || _openViewers.Count != 0 ||
            Environment.TickCount64 < _nextAutoRefreshAt ||
            Environment.TickCount64 - _lastGalleryMovement < 700 ||
            (!_autoRefreshPending && !_autoTreePending)) return;
        _autoUiRefreshActive = true;
        try
        {
            // Publish media first. Rebuilding the folder tree can be expensive
            // on a large library; it must not block a pending gallery refresh.
            if (_autoRefreshPending)
            {
                _autoRefreshPending = false;
                await LoadPageAsync(automatic: true);
            }
            else if (_autoTreePending)
            {
                _autoTreePending = false;
                await ReloadSourcesAsync();
            }
        }
        catch (Exception ex)
        {
            _autoRefreshPending = _autoTreePending = true;
            _nextAutoRefreshAt = Environment.TickCount64 + 3000;
            if (_isReady) AutoIndexStatus.Text = "Auto: ponowienie widoku";
            if (_isReady) AutoScanDetail.Text = "Odświeżanie: " + ex.Message;
        }
        finally { _autoUiRefreshActive = false; }
    }

    private async Task AutoIndexTickAsync()
    {
        if (_isReady && ForegroundMediaPriority.IsActive)
        {
            AutoIndexStatus.Text = "Auto: priorytet podglądu";
            return;
        }
        if (_isReady && _autoCheckTask is not null) { RenderAutoActivity(); return; }
        if (!_isReady || _nasSettingsBusy || _autoTransition || _manualScanActive || _registeringLocation ||
            AutoIndexBox.IsChecked != true || _autoCheckTask is not null) return;

        if (!_isReady || _manualScanActive || _registeringLocation || AutoIndexBox.IsChecked != true) return;

        var sources = _sources.Select(row => row.Source).ToArray();
        using var cts = new CancellationTokenSource();
        _autoCheckCancellation = cts;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        _autoStartedAt = Environment.TickCount64;
        _autoActivityAt = _autoStartedAt;
        _autoActivity = null;
        var progress = new Progress<ScanActivity>(p =>
        {
            if (!_isReady || !ReferenceEquals(_autoCheckCancellation, cts) || cts.IsCancellationRequested) return;
            _autoActivity = p;
            _autoActivityAt = Environment.TickCount64;
            RenderAutoActivity();
        });
        var task = Task.Run(() => CheckSourcesWithNasAsync(sources, cts.Token, progress), cts.Token);
        _autoCheckTask = task;
        try
        {
            var result = await task;
            if (!_isReady || cts.IsCancellationRequested || result is null) return;
            AutoScanDetail.Text = $"Autoindeks · {(result.Completed ? "zakończono" : "niepełna kontrola")} · {result.Discovered:N0} sprawdzonych · {result.Changed:N0} nowych/zm. · {result.Missing:N0} brakujących · {result.Errors:N0} błędów · {stopwatch.Elapsed.TotalSeconds:F1} s";
            if (result.Changed > 0 || result.Missing > 0)
            {
                _autoTreePending = true;
                // Refresh the current query even if the user's selection changed while syncing.
                _autoRefreshPending = true;
                AutoIndexStatus.Text = $"{(_nasMappings.ContainsKey(result.SourceId) ? "NAS" : "Auto")}: +/zm. {result.Changed:N0}, brak {result.Missing:N0}";
            }
            else
            {
                var old = sources.FirstOrDefault(source => source.Id == result.SourceId);
                if (old is not null && old.IsOnline != result.Online) _autoTreePending = true;
                AutoIndexStatus.Text = _nasMappings.ContainsKey(result.SourceId) ?
                    (result.Completed ? "NAS: aktualne" : "NAS: oczekuje na kontrolę") : !result.Online ? "Auto: offline, ponowię" :
                    result.RequiresReconcile || !result.Completed ? "Auto: oczekuje na kontrolę" : "Auto: aktualne";
            }
        }
        catch (OperationCanceledException) { if (_isReady) AutoScanDetail.Text = "Autoindeks: wstrzymano sprawdzanie."; }
        catch (Exception ex)
        {
            if (_isReady) { AutoIndexStatus.Text = "Auto: ponowię"; AutoScanDetail.Text = "Autoindeks: " + ex.Message; }
        }
        finally
        {
            if (ReferenceEquals(_autoCheckTask, task))
            {
                _autoCheckTask = null;
                _autoCheckCancellation = null;
                _autoActivity = null;
            }
        }
    }

    private async Task<ScanResult?> CheckSourcesWithNasAsync(LibrarySource[] sources, CancellationToken ct, IProgress<ScanActivity> progress)
    {
        var mapped = sources.Where(source => _nasMappings.ContainsKey(source.Id)).ToArray();
        var local = sources.Where(source => !_nasMappings.ContainsKey(source.Id)).ToArray();
        if (mapped.Length == 0) return await _autoMonitor.CheckAsync(local, ct, progress);
        // Keep local sources working, but never start SMB watchers/full enumeration for mapped roots.
        int slot = (_nasRoundRobin++ & int.MaxValue) % (mapped.Length + (local.Length > 0 ? 1 : 0));
        if (slot == mapped.Length) return await _autoMonitor.CheckAsync(local, ct, progress);
        var source = mapped[slot];
        var mapping = _nasMappings[source.Id];
        progress.Report(new ScanActivity(source.Root, source.Root, "NAS: synchronizacja"));
        return await _nasSync.CheckAsync(source, mapping, NasWorkerPreferences.Token(source.Id, mapping), ct, progress);
    }

    private async void NasWorker_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _nasSettingsBusy || _autoUiRefreshActive || _autoTransition || _manualScanActive || _registeringLocation) return;
        var source = _sources.FirstOrDefault(row => row.Source.Id == _selectedSourceId)?.Source;
        if (source is null)
        {
            OperationStatus.Text = "Wybierz zarejestrowane źródło SMB po lewej.";
            return;
        }
        _nasSettingsBusy = true;
        try
        {
            await PauseAutoCheckAsync();
            _nasMappings.TryGetValue(source.Id, out var old);
            var endpoint = new TextBox { Header = "Adres HTTPS workera (lub lokalny tunel HTTP)", Text = old?.Endpoint ?? "http://127.0.0.1:8766/" };
            var root = new TextBox { Header = "Identyfikator źródła NAS", Text = old?.RootId ?? "" };
            var token = new PasswordBox { Header = "Token API (nie token administratora)" };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = source.Root, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(endpoint); panel.Children.Add(root); panel.Children.Add(token);
            if (old is not null) panel.Children.Add(new TextBlock { Text = "Pusty token zachowuje obecny tylko przy niezmienionym adresie i ID.", TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog { XamlRoot=LayoutRoot.XamlRoot, Title="NAS Worker", Content=panel,
                PrimaryButtonText="Zapisz", SecondaryButtonText="Wyłącz NAS", CloseButtonText="Anuluj",
                IsSecondaryButtonEnabled=old is not null };
            var action = await dialog.ShowAsync();
            if (action == ContentDialogResult.None || !_isReady) return;
            var next = new Dictionary<long, NasWorkerMapping>(_nasMappings);
            if (action == ContentDialogResult.Secondary)
            {
                next.Remove(source.Id);
                await _database.ClearNasCursorAsync(source.Id);
            }
            else
            {
                if (!source.Root.StartsWith(@"\\", StringComparison.Ordinal))
                    throw new InvalidOperationException("NAS wymaga zarejestrowanego udziału UNC.");
                var mapping = new NasWorkerMapping(endpoint.Text.Trim(), root.Text.Trim());
                _ = mapping.Validate();
                if (string.IsNullOrWhiteSpace(token.Password))
                {
                    if (old is null || old.Key != mapping.Key)
                        throw new InvalidOperationException("Podaj token API dla nowego mapowania.");
                    _ = NasWorkerPreferences.Token(source.Id, mapping);
                }
                else NasWorkerPreferences.SaveToken(source.Id, mapping, token.Password.Trim());
                next[source.Id] = mapping;
                // Reconfiguration must force a fresh manifest even when a previous cursor exists.
                await _database.ClearNasCursorAsync(source.Id);
            }
            NasWorkerPreferences.Save(next);
            _nasMappings = next;
            _autoIndexTimer.Interval = TimeSpan.FromSeconds(_nasMappings.Count > 0 ? 2 : 5);
            _autoMonitor.Dispose();
            OperationStatus.Text = action==ContentDialogResult.Secondary
                ? "NAS wyłączony dla źródła; powrót do kontroli SMB."
                : "NAS zapisany. Autoindeks sprawdzi znacznik udziału i pobierze manifest.";
        }
        catch (Exception ex) { if (_isReady) OperationStatus.Text="NAS: "+ex.Message; }
        finally { _nasSettingsBusy=false; }
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _nasSettingsBusy || _activeOperation is not null || _registeringLocation || _manualScanActive) return;
        var source = _sources.FirstOrDefault(s => s.Source.Id == _selectedSourceId)?.Source;
        if (source is null)
        {
            OperationStatus.Text = "Najpierw wybierz jeden z folderów po lewej stronie.";
            return;
        }

        using var cts = new CancellationTokenSource();
        _manualScanActive = true;
        SetOperation(cts, true);
        OperationStatus.Text = "Sprawdzanie zmian: " + source.Root;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await PauseAutoCheckAsync();
            cts.Token.ThrowIfCancellationRequested();
            bool scanning = true;
            var progress = new Progress<ScanActivity>(p =>
            {
                if (_isReady && scanning && ReferenceEquals(_activeOperation, cts) && !cts.IsCancellationRequested)
                    OperationStatus.Text = $"{p.Stage} · {p.Scanned:N0} plików · {p.Changed:N0} nowych/zm. · {p.Errors:N0} błędów · {p.Scanned / Math.Max(1, stopwatch.Elapsed.TotalSeconds):N0}/s · {p.Path}";
            });
            ScanResult result;
            try
            {
                result = await Task.Run(() => _nasMappings.TryGetValue(source.Id, out var mapping)
                    ? _nasSync.CheckAsync(source, mapping, NasWorkerPreferences.Token(source.Id, mapping), cts.Token, progress, forceManifest: true)
                    : _indexer.ScanAsync(source, ct: cts.Token, activity: progress), cts.Token);
            }
            finally { scanning = false; }
            if (!_isReady) return;
            _autoMonitor.MarkManualScan(result);
            OperationStatus.Text = $"Sprawdzono {result.Discovered:N0} · nowych/zmienionych {result.Changed:N0} · brak {result.Missing:N0} · {stopwatch.Elapsed.TotalSeconds:F1} s" +
                (result.Completed ? ". Klasyfikacje można odczytać osobno." : $" · niepełny skan ({result.Errors} błędów), indeks zachowany.");
            await ReloadSourcesAsync();
            await LoadPageAsync();
        }
        catch (OperationCanceledException)
        {
            if (_isReady) OperationStatus.Text = "Anulowano. Zapisane wpisy pozostają w SQLite.";
        }
        catch (Exception ex)
        {
            if (_isReady) OperationStatus.Text = "Błąd indeksowania (bez czyszczenia katalogu): " + ex.Message;
        }
        finally
        {
            _manualScanActive = false;
            SetOperation(cts, false);
        }
    }

    private async void ImportRatings_Click(object sender, RoutedEventArgs e)
        => await RunRatingImportAsync(_selectedSourceId);

    private async Task<RatingImportResult> ImportRatingsWithProgressAsync(long? sourceId,
        CancellationTokenSource cts)
    {
        // Progress<T> is created on the UI thread; ignore delayed callbacks
        // from a completed/canceled operation.
        bool reporting = true;
        var progress = new Progress<RatingImportProgress>(p => _uiDispatcher.TryEnqueue(() =>
        {
            if (!_isReady || !reporting || !ReferenceEquals(_activeOperation, cts) || cts.IsCancellationRequested)
                return;
            var percent = p.Total > 0 ? 100.0 * p.Checked / p.Total : 100;
            var eta = p.FilesPerSecond > 0 && p.Remaining / p.FilesPerSecond < 8640000
                ? TimeSpan.FromSeconds(Math.Ceiling(p.Remaining / p.FilesPerSecond)).ToString(@"d\.hh\:mm\:ss") : "—";
            OperationStatus.Text = $"Klasyfikacja: {p.Checked:N0}/{p.Total:N0} ({percent:F1}%) · " +
                $"{p.FilesPerSecond:F0} plików/s · ETA {eta} · wątki {p.Workers} · błędy prób {p.FailedAttempts:N0} · timeout {p.TimedOut:N0}";
            ScanProgress.IsIndeterminate = p.Total == 0;
            ScanProgress.Value = Math.Clamp(percent, 0, 100);
            RatingPathStatus.Text = p.TimeoutExample is not null ? "Przykładowy timeout: " + p.TimeoutExample :
                p.CurrentPath is null ? "" : "Odczyt ocen · ostatnio rozpoczęty: " + p.CurrentPath;
            RatingPathStatus.Visibility = p.CurrentPath is null ? Visibility.Collapsed : Visibility.Visible;
            ToolTipService.SetToolTip(RatingPathStatus, RatingPathStatus.Text);
        }));
        try
        {
            return await Task.Run(() => _ratingImporter.ImportPendingAsync(sourceId, progress, cts.Token),
                cts.Token);
        }
        finally { reporting = false; if (_isReady) RatingPathStatus.Visibility = Visibility.Collapsed; }
    }

    private static string RatingImportSummary(RatingImportResult result) =>
        result.Remaining == 0
            ? $"Klasyfikacja zakończona: {result.Imported:N0} nowych odczytów."
            : $"Klasyfikacja: {result.Imported:N0} nowych odczytów; " +
              $"{result.Remaining:N0} nadal oczekuje · timeout {result.TimedOut:N0} · błędy prób {result.FailedAttempts:N0}. " +
              (result.WorkersBusy ? "Odczyty systemowe nadal zablokowane; spróbuj później lub uruchom aplikację ponownie." : "Możesz wznowić.") +
              (result.TimeoutExample is null ? "" : " Przykładowy timeout: " + result.TimeoutExample);

    private async Task RunRatingImportAsync(long? sourceId)
    {
        if (!_isReady || _activeOperation is not null || _registeringLocation) return;
        using var cts = new CancellationTokenSource();
        SetOperation(cts, true);
        OperationStatus.Text = "Wznawianie klasyfikacji z SQLite — bez zapisywania metadanych.";
        try
        {
            var result = await ImportRatingsWithProgressAsync(sourceId, cts);
            OperationStatus.Text = RatingImportSummary(result);
            await LoadPageAsync();
        }
        catch (OperationCanceledException)
        {
            OperationStatus.Text = "Odczyt ocen anulowany. Zapisany postęp pozostał w SQLite.";
            await LoadPageAsync();
        }
        catch (Exception ex)
        {
            OperationStatus.Text = "Nie udało się odczytać ocen: " + ex.Message;
        }
        finally
        {
            SetOperation(cts, false);
        }
    }

    private void SetOperation(CancellationTokenSource source, bool active)
    {
        _activeOperation = active ? source : null;
        if (!_isReady) return;
        ScanButton.IsEnabled = !active;
        RatingButton.IsEnabled = !active;
        AddSourceButton.IsEnabled = !active;
        AddDriveButton.IsEnabled = !active;
        BrowseSourceButton.IsEnabled = !active;
        CancelButton.IsEnabled = active;
        ScanProgress.IsIndeterminate = active;
        if (!active) ScanProgress.Value = 0;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _activeOperation?.Cancel();
        OperationStatus.Text = "Trwa anulowanie bieżącej operacji...";
    }
}

