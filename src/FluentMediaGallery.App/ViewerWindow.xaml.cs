using System.Collections.ObjectModel;
using System.Diagnostics;
using FluentMediaGallery.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Foundation;
using PointerDeviceType = Microsoft.UI.Input.PointerDeviceType;
using Pointer = Microsoft.UI.Xaml.Input.Pointer;
using VirtualKey = Windows.System.VirtualKey;

namespace FluentMediaGallery.App;

public sealed record GalleryViewContext(
    long? SourceId, string? FolderPath, bool FavoritesOnly,
    string Search, string SortKey = "modified-desc");

/// <summary>
/// Standalone WinUI viewer window. Captures source/search/favorites/sort context
/// at launch so gallery changes cannot silently change viewer navigation.
/// Every page comes from SQLite; never materializes the full library.
/// </summary>
public sealed partial class ViewerWindow : Window
{
    private const int PageSize = 100;
    private readonly LibraryDatabase _database;
    private readonly FavoritesService _favorites;
    private readonly ShellThumbnailCache _thumbnailCache;
    private readonly GalleryViewContext _context;
    private readonly Action _onFavoriteChanged;
    private readonly ObservableCollection<MediaRow> _currentPage = new();
    private readonly DispatcherQueue _dispatcher;
    private long _total;
    private long _offset;
    private long _selectedMediaId;
    private int _loadVersion;
    private IDisposable? _loadPriority;
    private IDisposable? _videoPriority;
    private long _videoPriorityStarted;
    private bool _videoBuffering;
    private bool _videoFailed;
    private MediaPlaybackState? _lastVideoState;
    private bool _videoSeekPending;
    private double _videoSeekTarget;
    private const double VideoBufferTargetSeconds = 30;
    private const long VideoWarmupLimitMs = 10000;
    private const long VideoStallLimitMs = 120000;
    private bool _filmstripVisible = true;
    private bool _suppressFilmstrip;
    private bool _updatingZoom;
    private bool _navigating;
    private bool _writeConfirmed;
    private bool _ready;
    private bool _externalFile;
    private IReadOnlyList<string> _externalPaths = Array.Empty<string>();
    private bool _externalViewOrder;
    private bool _detailsVisible;
    private double _imageWidth;
    private double _imageHeight;
    private double _fitScale = 1;
    // The image's layout size is 50% of decoded pixels. This permits 5–800%
    // real zoom while keeping WinUI ScrollViewer.zoomFactor within [0.1, 16].
    private const double ImageBaseScale = 0.5;
    private double _currentPercent = 100;
    private bool _fitToWindow = true;
    private long _loadedPageStart = -1;
    private int _selectedLocalIndex = -1;
    private Storyboard? _previousFade;
    private Storyboard? _nextFade;
    private Storyboard? _filmstripAnimation;
    private Storyboard? _detailsAnimation;
    private Storyboard? _imageSlide;
    private int _slideDirection;
    private bool _isVideo;
    private MediaPlayerElement? _videoElement;
    private MediaPlayer? _videoPlayer;
    private MediaSource? _videoSource;
    private int _videoVersion;
    private TypedEventHandler<MediaPlayer, object>? _videoOpenedHandler;
    private TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs>? _videoFailedHandler;
    private TypedEventHandler<MediaPlaybackSession, object>? _bufferingStartedHandler;
    private TypedEventHandler<MediaPlaybackSession, object>? _bufferingEndedHandler;
    private TypedEventHandler<MediaPlaybackSession, object>? _seekCompletedHandler;
    private string _videoFormat = "";
    private DispatcherQueueTimer? _videoUiTimer;
    private bool _videoControlsVisible;
    private bool _videoControlsReady;
    private bool _updatingVideoControls;
    private bool _loopVideo;
    private uint? _videoSeekPointerId;
    private int _videoSeekVersion;
    private bool _videoWantsPlayback;
    private bool _resumeAfterVideoSeek;
    private double? _pendingVideoSeek;
    private long _videoSeekRefreshAfter;
    private DispatcherQueueTimer? _videoSeekTimer;
    private double _videoDurationSeconds;
    private Pointer? _panPointer;
    private Point _panLastPoint;
    private double _panTargetX;
    private double _panTargetY;

    public ViewerWindow(LibraryDatabase database, FavoritesService favorites,
        ShellThumbnailCache thumbnailCache, GalleryViewContext context, Action onFavoriteChanged)
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleDragRegion);
        AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        AppWindow.TitleBar.ButtonForegroundColor = Microsoft.UI.Colors.White;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 65, 68, 74);
        AppWindow.TitleBar.ButtonHoverForegroundColor = Microsoft.UI.Colors.White;
        _database = database;
        _favorites = favorites;
        _thumbnailCache = thumbnailCache;
        _context = context;
        _onFavoriteChanged = onFavoriteChanged;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _videoUiTimer = _dispatcher.CreateTimer();
        _videoUiTimer.Interval = TimeSpan.FromMilliseconds(200);
        _videoUiTimer.Tick += (_, _) => RefreshVideoControls();
        // Coalesce mouse moves: seek to the newest requested frame at most
        // once per 60 ms while dragging, rather than flooding the decoder.
        _videoSeekTimer = _dispatcher.CreateTimer();
        _videoSeekTimer.Interval = TimeSpan.FromMilliseconds(60);
        _videoSeekTimer.IsRepeating = true;
        _videoSeekTimer.Tick += (_, _) => FlushVideoScrub();
        VideoSeekSlider.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler(VideoSeek_Pressed), true);
        VideoSeekSlider.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler(VideoSeek_Released), true);
        VideoSeekSlider.AddHandler(UIElement.PointerCaptureLostEvent,
            new PointerEventHandler(VideoSeek_Released), true);
        VideoSeekSlider.AddHandler(UIElement.PointerCanceledEvent,
            new PointerEventHandler(VideoSeek_Canceled), true);
        Filmstrip.ItemsSource = _currentPage;
        _filmstripVisible = ViewerPreferences.ReadFilmstrip();
        FilmstripRow.Height = new GridLength(_filmstripVisible ? 90 : 0);
        FilmstripBorder.Visibility = _filmstripVisible ? Visibility.Visible : Visibility.Collapsed;
        UpdateFilmstripLabels();

        ViewerRoot.AddHandler(UIElement.KeyDownEvent,
            new KeyEventHandler(Viewer_KeyDown), true);
        PhotoSurface.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(Viewer_MouseWheel), true);

        this.AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = 1440, Height = 920 });
        FullImage.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler(PhotoPan_Pressed), true);
        FullImage.AddHandler(UIElement.PointerMovedEvent,
            new PointerEventHandler(PhotoPan_Moved), true);
        FullImage.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler(PhotoPan_Released), true);
        FullImage.AddHandler(UIElement.PointerCanceledEvent,
            new PointerEventHandler(PhotoPan_Canceled), true);
        FullImage.AddHandler(UIElement.PointerCaptureLostEvent,
            new PointerEventHandler(PhotoPan_Canceled), true);
        this.Closed += (_, _) =>
        {
            ++_loadVersion;
            _ready = false;
            try
            {
                EndPhotoPan();
                foreach (var row in _currentPage) row.ReleaseThumbnail();
            }
            finally
            {
                try { CloseVideo(); }
                finally { ReleaseLoadPriority(); ReleaseVideoPriority(); }
            }
        };
    }

    private void BeginLoadPriority() => _loadPriority ??= ForegroundMediaPriority.Enter();

    private void ReleaseLoadPriority()
    {
        _loadPriority?.Dispose();
        _loadPriority = null;
    }

    private void BeginVideoPriority()
    {
        _videoPriority ??= ForegroundMediaPriority.Enter();
        _videoPriorityStarted = Environment.TickCount64;
    }

    private void ReleaseVideoPriority()
    {
        _videoPriority?.Dispose();
        _videoPriority = null;
    }

    // Only the native playback engine controls its actual read-ahead. If it
    // exposes buffered ranges, aim for 30 seconds; do not hold the background
    // forever when ranges are absent or the decoder prefers a smaller buffer.
    private void RefreshVideoPriority(MediaPlaybackSession session)
    {
        var state = session.PlaybackState;
        if (state == MediaPlaybackState.Buffering && _lastVideoState != state && _videoPriority is null)
            BeginVideoPriority();
        _lastVideoState = state;
        if (_videoPriority is null) return;
        var elapsed = Environment.TickCount64 - _videoPriorityStarted;
        if (elapsed >= VideoStallLimitMs)
        {
            _videoSeekPending = false;
            ReleaseVideoPriority();
            return;
        }
        if (!_videoControlsReady || state is MediaPlaybackState.Opening or MediaPlaybackState.Buffering)
            return;
        if (_videoSeekPointerId.HasValue) return;
        if (_videoSeekPending && elapsed < 5000) return;
        _videoSeekPending = false;
        // Hold briefly to avoid a release/reacquire race at a seek or open.
        if (elapsed < 350) return;
        if (!_videoWantsPlayback || state == MediaPlaybackState.Paused)
        {
            ReleaseVideoPriority();
            return;
        }

        double? buffered = null;
        try
        {
            var position = session.Position;
            foreach (var range in session.GetBufferedRanges())
            {
                if (range.Start <= position && range.End >= position)
                    buffered = Math.Max(buffered ?? 0, (range.End - position).TotalSeconds);
            }
        }
        catch (Exception ex) { Debug.WriteLine("Buffered ranges: " + ex.Message); }
        var remaining = Math.Max(0, (session.NaturalDuration - session.Position).TotalSeconds);
        var target = Math.Min(VideoBufferTargetSeconds, remaining);
        if (buffered.HasValue && buffered.Value >= target ||
            state == MediaPlaybackState.Playing && elapsed >= VideoWarmupLimitMs ||
            state == MediaPlaybackState.None)
            ReleaseVideoPriority();
    }

    /// <summary>Open a frozen snapshot of the Explorer folder without indexing it.</summary>
    public async Task OpenExternalAsync(string path, Task<ExplorerFolderSnapshot> snapshotTask)
    {
        _ready = true;
        _externalFile = true;
        _navigating = true;
        BeginLoadPriority();
        try
        {
            var fullPath = Path.GetFullPath(path);
            FileTitle.Text = Path.GetFileName(fullPath);
            LoadingIndicator.IsActive = true;
            var snapshot = await snapshotTask;
            if (!_ready) return;
            _externalPaths = snapshot.Paths;
            _externalViewOrder = snapshot.IsExplorerOrder;
            _total = _externalPaths.Count;
            _offset = Math.Max(0, Array.FindIndex(_externalPaths.ToArray(),
                p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase)));
            _loadedPageStart = -1;
            await ShowCurrentAsync();
        }
        catch (Exception ex)
        {
            if (_ready)
            {
                LoadingIndicator.IsActive = false;
                FileTitle.Text = Path.GetFileName(path);
                ImageMessage.Text = "Nie można otworzyć pliku: " + ex.Message;
            }
        }
        finally { _navigating = false; ReleaseLoadPriority(); }
    }

    private async Task<IReadOnlyList<MediaEntry>> ReadExternalPageAsync(int pageStart)
    {
        var paths = _externalPaths.Skip(pageStart).Take(PageSize).ToArray();
        return await Task.Run(async () =>
        {
            var result = new List<MediaEntry>(paths.Length);
            var indexed = new Dictionary<string, MediaEntry>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(_database.DatabasePath))
            {
                try
                {
                    foreach (var item in await _database.GetByPathsAsync(paths))
                        indexed[item.FullPath] = item;
                }
                catch (Exception ex) { Debug.WriteLine("External page lookup: " + ex.Message); }
            }

            foreach (var path in paths)
            {
                if (indexed.TryGetValue(path, out var item))
                {
                    result.Add(item);
                    continue;
                }
                long size = 0, modified = 0, created = 0;
                try
                {
                    var info = new FileInfo(path);
                    size = info.Length;
                    modified = info.LastWriteTimeUtc.Ticks;
                    created = info.CreationTimeUtc.Ticks;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Preserve the frozen slot even if the file disappears.
                }
                result.Add(new MediaEntry(0, 0, path, Path.GetFileName(path),
                    MediaFormats.Identify(path) ?? MediaKind.Photo, size, modified, null, null, false, created));
            }
            return (IReadOnlyList<MediaEntry>)result;
        });
    }

    public async Task OpenAtAsync(long offset, long? expectedMediaId = null)
    {
        _ready = true;
        _navigating = true;
        BeginLoadPriority();
        try
        {
            _total = await _database.CountFilteredAsync(_context.SourceId, _context.FavoritesOnly,
                _context.Search, folderPath: _context.FolderPath);
            if (!_ready) return;
            _offset = Math.Clamp(offset, 0, Math.Max(0, _total - 1));
            ZoomLabel.Text = "—%";
            if (_total > 0 && expectedMediaId.HasValue)
            {
                var preview = await _database.GetPageAsync((int)_offset, 1, _context.FavoritesOnly,
                    _context.Search, sourceId: _context.SourceId, folderPath: _context.FolderPath,
                    sortKey: _context.SortKey);
                if (!_ready) return;
                if (preview.Count == 0 || preview[0].Id != expectedMediaId.Value)
                {
                    var found = await Task.Run(() => _database.GetOffsetForMediaIdAsync(
                        expectedMediaId.Value, _context.FavoritesOnly, _context.Search,
                        _context.SourceId, _context.FolderPath, _context.SortKey));
                    if (!_ready) return;
                    if (!found.HasValue)
                    {
                        ImageMessage.Text = "Wybrany plik nie należy już do tego widoku. Odśwież galerię.";
                        return;
                    }
                    _offset = found.Value;
                    _total = await _database.CountFilteredAsync(_context.SourceId, _context.FavoritesOnly,
                        _context.Search, folderPath: _context.FolderPath);
                    if (!_ready) return;
                }
            }
            if (_total > 0) await ShowCurrentAsync(expectedMediaId);
            else ImageMessage.Text = "Brak plików w wybranym widoku.";
            if (!_ready) return;
            if (_isVideo) VideoPlayButton.Focus(FocusState.Programmatic);
            else PreviousButton.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            if (_ready) ImageMessage.Text = "Błąd otwierania podglądu: " + ex.Message;
        }
        finally { _navigating = false; ReleaseLoadPriority(); }
    }

    private async Task ShowCurrentAsync(long? expectedMediaId = null)
    {
        var ticket = ++_loadVersion;
        BeginLoadPriority();
        try { await ShowCurrentCoreAsync(ticket, expectedMediaId); }
        catch (Exception ex)
        {
            // Page queries and filmstrip updates happen before image/video load.
            // Never let an exception escape an async-void input handler.
            if (!_ready || ticket != _loadVersion) return;
            StopVideo();
            _selectedMediaId = 0;
            FavoriteButton.IsEnabled = false;
            LoadingIndicator.IsActive = false;
            ImageMessage.Text = "Błąd wczytywania podglądu: " + ex.Message;
        }
        finally { if (ticket == _loadVersion) ReleaseLoadPriority(); }
    }

    private async Task ShowCurrentCoreAsync(int ticket, long? expectedMediaId)
    {
        if (!_ready || _total <= 0) return;

        var pageStart = (int)((_offset / PageSize) * PageSize);
        // Keep the same MediaRow/BitmapImage objects while moving inside one page.
        // Rebuilding the collection on every photo was causing the filmstrip to blink.
        if (_loadedPageStart != pageStart)
        {
            var pageItems = _externalFile ? await ReadExternalPageAsync(pageStart) :
                await _database.GetPageAsync(pageStart, PageSize, _context.FavoritesOnly,
                _context.Search, sourceId: _context.SourceId, folderPath: _context.FolderPath,
                sortKey: _context.SortKey);
            if (ticket != _loadVersion || !_ready) return;
            foreach (var stale in _currentPage) stale.ReleaseThumbnail();
            _currentPage.Clear();
            foreach (var item in pageItems) _currentPage.Add(new MediaRow(item));
            _loadedPageStart = pageStart;
            _selectedLocalIndex = -1;
        }
        int localIndex = (int)(_offset - pageStart);
        if (localIndex < 0 || localIndex >= _currentPage.Count ||
            (expectedMediaId.HasValue && _currentPage[localIndex].Entry.Id != expectedMediaId.Value))
        {
            _selectedMediaId = 0;
            FavoriteButton.IsEnabled = false;
            FullImage.Source = null;
            LoadingIndicator.IsActive = false;
            ImageMessage.Text = "Widok zmienił się w trakcie nawigacji. Otwórz podgląd ponownie.";
            return;
        }

        _suppressFilmstrip = true;
        try
        {
            if (_selectedLocalIndex >= 0 && _selectedLocalIndex < _currentPage.Count)
                _currentPage[_selectedLocalIndex].SetCurrent(false);
            _selectedLocalIndex = localIndex;
            _currentPage[localIndex].SetCurrent(true);
            Filmstrip.ScrollIntoView(_currentPage[localIndex]);
        }
        finally { _suppressFilmstrip = false; }

        var media = _currentPage[localIndex].Entry;
        // A metadata-only refresh (e.g. toggling the heart) must not restart
        // the currently playing video or lose its playback position.
        bool keepVideo = media.Kind == MediaKind.Video && media.Id > 0 && _selectedMediaId == media.Id &&
            _videoSource is not null;
        _selectedMediaId = media.Id;
        FileTitle.Text = media.Name;
        ContextTitle.Text = _externalFile ? $"{_offset + 1:N0} / {_total:N0} · " +
            (_externalViewOrder ? "Kolejność Eksploratora" : "Folder · nazwa ↑") :
            $"{_offset + 1:N0} / {_total:N0} · {GetContextLabel()} · {_context.SortKey}";
        FavoriteButton.Content = media.IsFavorite ? "♥ W ulubionych (L)" : "♡ Dodaj do ulubionych (L)";
        FavoriteButton.IsEnabled = media.Id > 0;
        if (_externalFile && media.Id <= 0)
            FavoriteButton.Content = "Poza biblioteką";
        PreviousButton.IsEnabled = _offset > 0;
        NextButton.IsEnabled = _offset + 1 < _total;
        DetailsNameText.Text = media.Name;
        DetailsTypeText.Text = media.Kind == MediaKind.Video ? "Film" : "Zdjęcie";
        DetailsSizeText.Text = $"{media.Size / 1024d / 1024d:0.##} MB";
        FileSizeLabel.Text = media.Size >= 1024L * 1024
            ? $"{media.Size / 1048576d:0.##} MB"
            : $"{media.Size / 1024d:0} KB";
        DetailsRatingText.Text = media.FileRating.HasValue
            ? $"Klasyfikacja: {FavoriteRatingPolicy.ToStars(media.FileRating.Value)} ★ ({media.FileRating}/99)"
            : "Klasyfikacja: brak / nieodczytana";
        DetailsPathText.Text = media.FullPath;
        var extension = Path.GetExtension(media.FullPath).TrimStart('.').ToUpperInvariant();
        var format = extension is "JPEG" or "JPE" ? "JPG" : extension;
        if (keepVideo) return;
        EndPhotoPan();
        StopVideo();
        _isVideo = media.Kind == MediaKind.Video;
        ZoomScroll.Visibility = _isVideo ? Visibility.Collapsed : Visibility.Visible;
        VideoHost.Visibility = _isVideo ? Visibility.Visible : Visibility.Collapsed;
        PhotoZoomControls.Visibility = _isVideo ? Visibility.Collapsed : Visibility.Visible;
        ImageMessage.VerticalAlignment = _isVideo ? VerticalAlignment.Center : VerticalAlignment.Bottom;
        Status.Text = format + " · wczytywanie wymiarów…";
        DetailsDimensionsText.Text = "Wymiary: wczytywanie…";
        ImageMessage.Text = "";
        // Invalidate the previous image geometry before any ViewChanged event.
        _imageWidth = 0;
        _imageHeight = 0;
        _fitToWindow = true;
        _currentPercent = 100;
        FullImage.Opacity = 0;
        FullImage.Source = null;
        if (!_isVideo) ZoomScroll.ChangeView(0, 0, 1f, disableAnimation: true);
        LoadingIndicator.IsActive = true;
        ZoomLabel.Text = "—%";

        try
        {
            if (_isVideo)
            {
                var movie = await StorageFile.GetFileFromPathAsync(media.FullPath);
                if (ticket != _loadVersion || !_ready) return;
                _slideDirection = 0;
                StartVideo(movie, format);
                return;
            }

            var sourceFile = await StorageFile.GetFileFromPathAsync(media.FullPath);
            using var imageStream = await sourceFile.OpenReadAsync();
            uint originalWidth = 0, originalHeight = 0;
            try
            {
                // Read original image dimensions without decoding all pixels or
                // relying on the downscaled BitmapImage preview dimensions.
                var decoder = await BitmapDecoder.CreateAsync(imageStream);
                originalWidth = decoder.OrientedPixelWidth;
                originalHeight = decoder.OrientedPixelHeight;
            }
            catch (Exception)
            {
                // Unsupported codec: BitmapImage may still render. Fall back
                // to preview dimensions rather than preventing the photo opening.
            }
            imageStream.Seek(0);
            var bitmap = new BitmapImage { DecodePixelWidth = 3840 };
            await bitmap.SetSourceAsync(imageStream);
            if (ticket != _loadVersion || !_ready) return;
            FullImage.Source = bitmap;
            await FitNewPhotoAsync(bitmap, ticket);
            if (ticket != _loadVersion || !_ready) return;
            SlidePhotoFromSide();
            var displayedWidth = originalWidth > 0 ? originalWidth : (uint)bitmap.PixelWidth;
            var displayedHeight = originalHeight > 0 ? originalHeight : (uint)bitmap.PixelHeight;
            Status.Text = $"{displayedWidth:N0} × {displayedHeight:N0} px  ·  {format}";
            DetailsDimensionsText.Text = $"Wymiary: {displayedWidth:N0} × {displayedHeight:N0} px";
        }
        catch (Exception ex)
        {
            if (ticket == _loadVersion && _ready)
            {
                StopVideo();
                ImageMessage.Text = "Nie można otworzyć: " + ex.Message;
                if (_isVideo) Status.Text = format + " · błąd odtwarzania";
            }
        }
        finally
        {
            // Video loading completes via MediaOpened/MediaFailed, not merely
            // when the source has been assigned to the asynchronous decoder.
            if (ticket == _loadVersion && _ready && _videoSource is null)
                LoadingIndicator.IsActive = false;
        }
    }

    private void StartVideo(StorageFile file, string format)
    {
        // Keep one rendering surface and player for the window's lifetime.
        // Releasing a player still attached to a WinUI MediaPlayerElement
        // can cause fatal native playback errors during navigation.
        if (_videoElement is null)
        {
            var element = new MediaPlayerElement
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Stretch = Stretch.Uniform
            };
            var player = new MediaPlayer();
            element.SetMediaPlayer(player);
            _videoPlayer = player;
            _videoElement = element;
            element.AreTransportControlsEnabled = false;
            VideoRenderHost.Children.Add(element);
        }

        var activePlayer = _videoPlayer!;
        var activeElement = _videoElement!;
        var source = MediaSource.CreateFromStorageFile(file);
        var version = ++_videoVersion;
        _videoFormat = format;
        _videoSource = source;
        _videoBuffering = false;
        _videoFailed = false;
        _lastVideoState = null;
        _videoSeekPending = false;
        BeginVideoPriority();
        // A persistent player can outlive many sources, so its identity alone
        // cannot validate a callback that was queued for an earlier film.
        _videoOpenedHandler = (sender, _) => Video_MediaOpened(sender, version);
        _videoFailedHandler = (sender, args) => Video_MediaFailed(sender, args, version);
        activePlayer.MediaOpened += _videoOpenedHandler;
        activePlayer.MediaFailed += _videoFailedHandler;
        // MediaPlaybackSession events are asynchronous; reject callbacks from
        // earlier sources even when the persistent MediaPlayer is reused.
        _bufferingStartedHandler = (_, _) => _dispatcher.TryEnqueue(() =>
        {
            if (!IsCurrentVideo(activePlayer, version)) return;
            if (!_videoBuffering) BeginVideoPriority();
            _videoBuffering = true;
        });
        _bufferingEndedHandler = (_, _) => _dispatcher.TryEnqueue(() =>
        {
            if (!IsCurrentVideo(activePlayer, version)) return;
            _videoBuffering = false;
            RefreshVideoControls();
        });
        _seekCompletedHandler = (_, _) => _dispatcher.TryEnqueue(() =>
        {
            if (!IsCurrentVideo(activePlayer, version)) return;
            TryReleaseVideo(() =>
            {
                if (Math.Abs(activePlayer.PlaybackSession.Position.TotalSeconds - _videoSeekTarget) < 1.5)
                    _videoSeekPending = false;
            });
            RefreshVideoControls();
        });
        activePlayer.PlaybackSession.BufferingStarted += _bufferingStartedHandler;
        activePlayer.PlaybackSession.BufferingEnded += _bufferingEndedHandler;
        activePlayer.PlaybackSession.SeekCompleted += _seekCompletedHandler;
        _videoControlsReady = false;
        _videoDurationSeconds = 0;
        ResetVideoScrub();
        _videoWantsPlayback = true;
        _updatingVideoControls = true;
        try
        {
            VideoSeekSlider.Value = 0;
            VideoSeekSlider.IsEnabled = false;
            VideoPositionText.Text = VideoDurationText.Text = "0:00";
            VideoPlayButton.Content = VideoCenterButton.Content = "▶";
            VideoVolumeSlider.Value = activePlayer.Volume * 100;
            VideoLoopButton.IsChecked = _loopVideo;
            activePlayer.IsLoopingEnabled = _loopVideo;
        }
        finally { _updatingVideoControls = false; }
        SetVideoControlsVisible(true);
        activeElement.AutoPlay = true;
        activeElement.Source = source;
        Status.Text = format + " · film";
        VideoPlayButton.Focus(FocusState.Programmatic);
        _videoUiTimer?.Start();
    }

    private bool IsCurrentVideo(MediaPlayer sender, int version) =>
        _ready && _isVideo && !_videoFailed && _videoSource is not null &&
        version == _videoVersion && ReferenceEquals(sender, _videoPlayer);

    private void Video_MediaOpened(MediaPlayer sender, int version)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (!IsCurrentVideo(sender, version)) return;
            LoadingIndicator.IsActive = false;
            var session = sender.PlaybackSession;
            var width = session.NaturalVideoWidth;
            var height = session.NaturalVideoHeight;
            var duration = session.NaturalDuration;
            Status.Text = width > 0 && height > 0
                ? $"{width:N0} × {height:N0} px  ·  {_videoFormat}"
                : _videoFormat + " · film";
            DetailsDimensionsText.Text = width > 0 && height > 0
                ? $"Wymiary: {width:N0} × {height:N0} px"
                : "Wymiary: niedostępne";
            if (duration > TimeSpan.Zero)
                DetailsDimensionsText.Text += $" · {duration:c}";
            _videoControlsReady = true;
            RefreshVideoControls();
        });
    }

    private void Video_MediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args, int version)
    {
        var message = args.ErrorMessage;
        _dispatcher.TryEnqueue(() =>
        {
            if (!IsCurrentVideo(sender, version)) return;
            _videoFailed = true;
            _videoControlsReady = false;
            _videoWantsPlayback = false;
            ReleaseVideoPriority();
            ResetVideoScrub();
            _videoUiTimer?.Stop();
            VideoSeekSlider.IsEnabled = false;
            SetVideoControlsVisible(false);
            // Do not tear down the media pipeline from its failure callback.
            // Navigation/close will clear the source on the UI thread.
            LoadingIndicator.IsActive = false;
            Status.Text = _videoFormat + " · błąd odtwarzania";
            DetailsDimensionsText.Text = "Wymiary: niedostępne";
            ImageMessage.Text = "Nie można odtworzyć filmu. Sprawdź dostęp do pliku i kodeki Windows. " + message;
        });
    }

    private void StopVideo()
    {
        // Idempotent: navigation and ShowCurrentAsync can both call this.
        _videoUiTimer?.Stop();
        ReleaseVideoPriority();
        _videoBuffering = false;
        _lastVideoState = null;
        _videoSeekPending = false;
        _videoControlsReady = false;
        _videoWantsPlayback = false;
        ResetVideoScrub();
        if (_ready) SetVideoControlsVisible(false);
        if (_videoSource is null) return;
        ++_videoVersion;
        _videoSource = null;
        var player = _videoPlayer;
        var element = _videoElement;
        if (player is not null)
        {
            if (_videoOpenedHandler is not null)
                player.MediaOpened -= _videoOpenedHandler;
            if (_videoFailedHandler is not null)
                player.MediaFailed -= _videoFailedHandler;
            if (_bufferingStartedHandler is not null)
                TryReleaseVideo(() => player.PlaybackSession.BufferingStarted -= _bufferingStartedHandler);
            if (_bufferingEndedHandler is not null)
                TryReleaseVideo(() => player.PlaybackSession.BufferingEnded -= _bufferingEndedHandler);
            if (_seekCompletedHandler is not null)
                TryReleaseVideo(() => player.PlaybackSession.SeekCompleted -= _seekCompletedHandler);
            TryReleaseVideo(() =>
            {
                if (player.PlaybackSession.CanPause) player.Pause();
            });
        }
        _videoOpenedHandler = null;
        _videoFailedHandler = null;
        _bufferingStartedHandler = _bufferingEndedHandler = _seekCompletedHandler = null;
        if (element is not null)
        {
            TryReleaseVideo(() => element.AutoPlay = false);
            if (!TryReleaseVideo(() => element.Source = null) && player is not null)
                TryReleaseVideo(() => player.Source = null);
        }

        // Do not remove the rendering surface or explicitly dispose a source
        // during a transition. The playback engine may still be unwinding.
        // It releases its reference to the old source after it is disconnected.
    }

    private void CloseVideo()
    {
        var source = _videoSource;
        StopVideo();
        var player = _videoPlayer;
        var element = _videoElement;
        _videoPlayer = null;
        _videoElement = null;
        if (player is null || element is null) return;

        // Microsoft documents this shutdown order: clear Source, disconnect
        // the player from the element, and only then dispose native objects.
        // If detachment fails, do not close a still-attached native player.
        if (!TryReleaseVideo(() => element.SetMediaPlayer(null))) return;
        if (source is not null) TryReleaseVideo(source.Dispose);
        TryReleaseVideo(player.Dispose);
    }

    private static bool TryReleaseVideo(Action release)
    {
        try { release(); return true; }
        catch (Exception ex)
        {
            Debug.WriteLine("Video cleanup: " + ex.Message);
            return false;
        }
    }

    private void SetVideoControlsVisible(bool visible)
    {
        _videoControlsVisible = visible;
        VideoBar.Visibility = VideoCenterButton.Visibility =
            visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void VideoSurface_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_ready || _videoSource is null || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse ||
            !e.GetCurrentPoint(VideoSurfaceHitTarget).Properties.IsLeftButtonPressed) return;
        SetVideoControlsVisible(!_videoControlsVisible);
        if (!_videoControlsVisible) PreviousButton.Focus(FocusState.Programmatic);
        e.Handled = true;
    }

    private static string VideoTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds >= TimeSpan.MaxValue.TotalSeconds)
            return "0:00";
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1
            ? $"{(long)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }

    private void RefreshVideoControls()
    {
        var player = _videoPlayer;
        if (!_ready || !_isVideo || _videoFailed || _videoSource is null || player is null) return;
        try
        {
            var session = player.PlaybackSession;
            RefreshVideoPriority(session);
            if (!_videoControlsReady) return;
            _videoDurationSeconds = Math.Max(0, session.NaturalDuration.TotalSeconds);
            var position = Math.Clamp(session.Position.TotalSeconds, 0, _videoDurationSeconds);
            var playing = !_videoSeekPointerId.HasValue && _videoWantsPlayback &&
                (session.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering);
            _updatingVideoControls = true;
            VideoPlayButton.Content = VideoCenterButton.Content = playing ? "Ⅱ" : "▶";
            VideoDurationText.Text = VideoTime(_videoDurationSeconds);
            // A transient buffering state must not disable the slider and
            // steal pointer capture while the user is still dragging.
            VideoSeekSlider.IsEnabled = _videoSeekPointerId.HasValue ||
                (session.CanSeek && _videoDurationSeconds > 0);
            if (!_videoSeekPointerId.HasValue && Environment.TickCount64 >= _videoSeekRefreshAfter)
            {
                VideoPositionText.Text = VideoTime(position);
                VideoSeekSlider.Value = _videoDurationSeconds > 0 ? position / _videoDurationSeconds * 1000 : 0;
            }
            VideoVolumeSlider.Value = player.Volume * 100;
            VideoVolumeIcon.Glyph = player.IsMuted || player.Volume == 0 ? "\uE74F" : "\uE767";
            VideoLoopButton.IsChecked = _loopVideo;
        }
        catch (Exception ex) { Debug.WriteLine("Video controls: " + ex.Message); }
        finally { _updatingVideoControls = false; }
    }

    private void VideoPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (!_videoControlsReady || _videoSource is null || _videoPlayer is not { } player ||
            _videoSeekPointerId.HasValue) return;
        TryReleaseVideo(() =>
        {
            var playing = _videoWantsPlayback &&
                (player.PlaybackSession.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering);
            if (playing) player.Pause();
            else { BeginVideoPriority(); player.Play(); }
            _videoWantsPlayback = !playing;
        });
        RefreshVideoControls();
    }

    private void VideoMute_Click(object sender, RoutedEventArgs e)
    {
        if (_videoSource is null || _videoPlayer is not { } player) return;
        TryReleaseVideo(() => player.IsMuted = !player.IsMuted);
        RefreshVideoControls();
    }

    private void VideoVolume_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_updatingVideoControls || _videoSource is null || _videoPlayer is not { } player) return;
        TryReleaseVideo(() =>
        {
            player.Volume = Math.Clamp(e.NewValue / 100, 0, 1);
            if (player.Volume > 0) player.IsMuted = false;
        });
    }

    private void VideoLoop_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingVideoControls) return;
        _loopVideo = VideoLoopButton.IsChecked == true;
        if (_videoPlayer is { } player && _videoSource is not null)
            TryReleaseVideo(() => player.IsLoopingEnabled = _loopVideo);
    }

    private void VideoSeek_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_videoControlsReady || !VideoSeekSlider.IsEnabled || _videoSeekPointerId.HasValue ||
            _videoSource is null || _videoPlayer is not { } player) return;
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse &&
            !e.GetCurrentPoint(VideoSeekSlider).Properties.IsLeftButtonPressed) return;

        BeginVideoPriority();
        _videoSeekPointerId = e.Pointer.PointerId;
        _videoSeekVersion = _videoVersion;
        _pendingVideoSeek = null;
        _resumeAfterVideoSeek = false;
        TryReleaseVideo(() =>
        {
            var session = player.PlaybackSession;
            _resumeAfterVideoSeek = _videoWantsPlayback &&
                (session.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering);
            if (_resumeAfterVideoSeek) player.Pause();
        });
        // Track clicks may update Value before the bubbled PointerPressed.
        _pendingVideoSeek = VideoSeekSlider.Value;
        FlushVideoScrub();
        _videoSeekTimer?.Start();
    }

    private void FlushVideoScrub()
    {
        if (!_videoSeekPointerId.HasValue || _videoSeekVersion != _videoVersion ||
            !_videoControlsReady || !_pendingVideoSeek.HasValue) return;
        var value = _pendingVideoSeek.Value;
        _pendingVideoSeek = null;
        SeekVideo(value);
    }

    private void EndVideoScrub(uint pointerId, bool commit)
    {
        if (_videoSeekPointerId != pointerId) return;
        var version = _videoSeekVersion;
        var resume = _resumeAfterVideoSeek;
        var value = VideoSeekSlider.Value;
        ResetVideoScrub();
        if (!_ready || !_videoControlsReady || version != _videoVersion ||
            _videoSource is null || _videoPlayer is not { } player) return;

        if (commit)
        {
            // Always apply the final position, even if the last move hasn't
            // reached the preview timer. Let the native decoder catch up.
            SeekVideo(value);
            _videoSeekRefreshAfter = Environment.TickCount64 + 350;
        }
        if (resume)
            TryReleaseVideo(player.Play);
        RefreshVideoControls();
    }

    private void ResetVideoScrub()
    {
        _videoSeekTimer?.Stop();
        _videoSeekPointerId = null;
        _pendingVideoSeek = null;
        _resumeAfterVideoSeek = false;
        _videoSeekRefreshAfter = 0;
    }

    private void VideoSeek_Released(object sender, PointerRoutedEventArgs e)
        => EndVideoScrub(e.Pointer.PointerId, commit: true);

    private void VideoSeek_Canceled(object sender, PointerRoutedEventArgs e)
        => EndVideoScrub(e.Pointer.PointerId, commit: false);

    private void VideoSeek_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_updatingVideoControls || !_videoControlsReady || _videoSource is null) return;
        VideoPositionText.Text = VideoTime(e.NewValue / 1000 * _videoDurationSeconds);
        if (_videoSeekPointerId.HasValue)
        {
            _pendingVideoSeek = e.NewValue;
        }
        else
        {
            SeekVideo(e.NewValue);
            _videoSeekRefreshAfter = Environment.TickCount64 + 350;
        }
    }

    private void SeekVideo(double value)
    {
        if (!_videoControlsReady || _videoSource is null || _videoPlayer is not { } player ||
            _videoDurationSeconds <= 0) return;
        TryReleaseVideo(() =>
        {
            if (player.PlaybackSession.CanSeek)
            {
                // Reopen the foreground gate before issuing the native seek.
                BeginVideoPriority();
                _videoSeekPending = true;
                _videoSeekTarget = Math.Clamp(value, 0, 1000) / 1000 * _videoDurationSeconds;
                player.PlaybackSession.Position = TimeSpan.FromSeconds(_videoSeekTarget);
            }
        });
    }

    private void PhotoPan_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_ready || _isVideo || FullImage.Source is null || FullImage.Opacity == 0 || _panPointer is not null ||
            e.Pointer.PointerDeviceType != PointerDeviceType.Mouse ||
            (ZoomScroll.ScrollableWidth <= 0.5 && ZoomScroll.ScrollableHeight <= 0.5))
            return;

        var point = e.GetCurrentPoint(ZoomScroll);
        if (!point.Properties.IsLeftButtonPressed || !FullImage.CapturePointer(e.Pointer)) return;
        _panPointer = e.Pointer;
        _panLastPoint = point.Position;
        _panTargetX = ZoomScroll.HorizontalOffset;
        _panTargetY = ZoomScroll.VerticalOffset;
        e.Handled = true;
    }

    private void PhotoPan_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (_panPointer?.PointerId != e.Pointer.PointerId) return;
        var point = e.GetCurrentPoint(ZoomScroll);
        if (!point.Properties.IsLeftButtonPressed)
        {
            EndPhotoPan();
            return;
        }

        // Pointer coordinates stay relative to the stationary viewport, not
        // the image being moved; accumulated targets avoid asynchronous lag.
        _panTargetX = Math.Clamp(_panTargetX + _panLastPoint.X - point.Position.X,
            0, ZoomScroll.ScrollableWidth);
        _panTargetY = Math.Clamp(_panTargetY + _panLastPoint.Y - point.Position.Y,
            0, ZoomScroll.ScrollableHeight);
        _panLastPoint = point.Position;
        ZoomScroll.ChangeView(_panTargetX, _panTargetY, null, disableAnimation: true);
        e.Handled = true;
    }

    private void PhotoPan_Released(object sender, PointerRoutedEventArgs e)
    {
        if (_panPointer?.PointerId != e.Pointer.PointerId ||
            e.GetCurrentPoint(ZoomScroll).Properties.IsLeftButtonPressed) return;
        EndPhotoPan();
        e.Handled = true;
    }

    private void PhotoPan_Canceled(object sender, PointerRoutedEventArgs e)
    {
        if (_panPointer?.PointerId == e.Pointer.PointerId) EndPhotoPan();
    }

    private void EndPhotoPan()
    {
        var pointer = _panPointer;
        _panPointer = null; // Release can itself raise PointerCaptureLost.
        if (pointer is not null) FullImage.ReleasePointerCapture(pointer);
    }

    private string GetContextLabel()
    {
        if (_context.FavoritesOnly) return "Ulubione";
        if (_context.FolderPath is not null) return _context.FolderPath;
        return _context.SourceId is null ? "Cała galeria" : "Wybrane źródło";
    }

    private async Task FitNewPhotoAsync(BitmapImage bitmap, int ticket)
    {
        _imageWidth = bitmap.PixelWidth;
        _imageHeight = bitmap.PixelHeight;
        if (_imageWidth <= 0 || _imageHeight <= 0)
        {
            FullImage.Opacity = 1;
            return;
        }

        // ChangeView can be rejected while the old extent or zoom animation
        // is still active. Wait for the new layout, then explicitly fit at zero
        // offsets; do not reveal a frame at the previous photo's zoom.
        try
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                if (!_ready || ticket != _loadVersion ||
                    !ReferenceEquals(FullImage.Source, bitmap) || !_fitToWindow) return;
                RecalculateFit();
                ZoomScroll.UpdateLayout();
                FitToWindow(animate: false);
                await Task.Delay(25);
                if (!_ready || ticket != _loadVersion ||
                    !ReferenceEquals(FullImage.Source, bitmap) || !_fitToWindow) return;
                var target = Math.Clamp(_fitScale / ImageBaseScale, ZoomScroll.MinZoomFactor, ZoomScroll.MaxZoomFactor);
                if (Math.Abs(ZoomScroll.ZoomFactor - target) < 0.002 &&
                    ZoomScroll.HorizontalOffset < 1 && ZoomScroll.VerticalOffset < 1)
                    break;
            }
        }
        finally
        {
            if (_ready && ticket == _loadVersion && ReferenceEquals(FullImage.Source, bitmap))
                FullImage.Opacity = 1;
        }
    }

    private void ZoomScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_ready || _imageWidth <= 0 || _imageHeight <= 0 ||
            (Math.Abs(e.PreviousSize.Width - e.NewSize.Width) < 0.5 &&
             Math.Abs(e.PreviousSize.Height - e.NewSize.Height) < 0.5)) return;

        // DetailsPane changes the ScrollViewer width while PhotoSurface retains
        // its size. Perform the fit after WinUI has applied the new column width.
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_ready || _imageWidth <= 0 || _imageHeight <= 0) return;
            RecalculateFit();
            if (_fitToWindow) FitToWindow(animate: FullImage.Opacity != 0);
            else ChangeZoom(_currentPercent, animate: false);
        });
    }

    private void PhotoSurface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_ready || _imageWidth <= 0 || _imageHeight <= 0) return;
        RecalculateFit();
        if (_fitToWindow) FitToWindow(animate: FullImage.Opacity != 0);
        else ChangeZoom(_currentPercent, animate: false);
    }

    private void RecalculateFit()
    {
        if (_imageWidth <= 0 || _imageHeight <= 0) return;
        // If a new window hasn't completed its first layout yet, fall back to
        // the real AppWindow dimensions instead of fitting to a 1-pixel viewport.
        // PhotoSurface.SizeChanged will re-fit once WinUI reports the final size.
        var w = ZoomScroll.ActualWidth > 100
            ? ZoomScroll.ActualWidth - 2 : Math.Max(320, AppWindow.Size.Width - (_detailsVisible ? 295 : 5));
        var h = ZoomScroll.ActualHeight > 100
            ? ZoomScroll.ActualHeight - 2 : Math.Max(240, AppWindow.Size.Height - 210);
        _fitScale = Math.Min(w / _imageWidth, h / _imageHeight);
        _fitScale = Math.Clamp(_fitScale, 0.001, 10);
        FullImage.Width = Math.Max(1, _imageWidth * ImageBaseScale);
        FullImage.Height = Math.Max(1, _imageHeight * ImageBaseScale);
    }

    private void FitToWindow(bool animate = true)
    {
        if (_imageWidth <= 0) return;
        _fitToWindow = true;
        ChangeZoom(100 * _fitScale, animate: animate, fitting: true);
    }

    private void ChangeZoom(double percent, bool animate = true, bool fitting = false)
    {
        if (_imageWidth <= 0 || _imageHeight <= 0) return;
        if (!fitting) _fitToWindow = false;
        // Public percentage is relative to decoded image pixels. Internal
        // ScrollViewer factor is relative to the half-size layout image.
        var target = Math.Clamp(percent / (100 * ImageBaseScale), ZoomScroll.MinZoomFactor, ZoomScroll.MaxZoomFactor);
        _currentPercent = target * ImageBaseScale * 100;
        _updatingZoom = true;
        try
        {
            var viewportWidth = ZoomScroll.ViewportWidth > 0 ? ZoomScroll.ViewportWidth : ZoomScroll.ActualWidth;
            var viewportHeight = ZoomScroll.ViewportHeight > 0 ? ZoomScroll.ViewportHeight : ZoomScroll.ActualHeight;
            var oldFactor = ZoomScroll.ZoomFactor;
            var x = fitting ? 0d : CenteredZoomPolicy.Offset(_imageWidth * ImageBaseScale,
                viewportWidth, ZoomScroll.HorizontalOffset, oldFactor, target);
            var y = fitting ? 0d : CenteredZoomPolicy.Offset(_imageHeight * ImageBaseScale,
                viewportHeight, ZoomScroll.VerticalOffset, oldFactor, target);
            ZoomScroll.ChangeView(x, y, (float)target, disableAnimation: !animate);
            var display = Math.Clamp(_currentPercent, ZoomSlider.Minimum, ZoomSlider.Maximum);
            ZoomSlider.Value = display;
            ZoomLabel.Text = $"{_currentPercent:0}%";
            ZoomModeButton.Content = _fitToWindow ? "Dopasuj ✓" : "Dopasuj";
        }
        finally { _updatingZoom = false; }
    }

    private void ResetZoom() => FitToWindow();

    private void ZoomSlider_ValueChanged(object sender,
        Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_ready || _updatingZoom || _imageWidth <= 0) return;
        ChangeZoom(e.NewValue);
    }

    private void ZoomScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_ready || _updatingZoom || _imageWidth <= 0) return;
        // An intermediate notification from the old zoom must not replace
        // the intended fit percentage while a new photo is being fitted.
        if (FullImage.Opacity == 0 || e.IsIntermediate) return;
        _currentPercent = ZoomScroll.ZoomFactor * ImageBaseScale * 100;
        _updatingZoom = true;
        try
        {
            ZoomSlider.Value = Math.Clamp(_currentPercent, ZoomSlider.Minimum, ZoomSlider.Maximum);
            ZoomLabel.Text = $"{_currentPercent:0}%";
            ZoomModeButton.Content = _fitToWindow ? "Dopasuj ✓" : "Dopasuj";
        }
        finally { _updatingZoom = false; }
    }

    private void ZoomModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_fitToWindow) ChangeZoom(100);
        else FitToWindow();
    }

    private void ZoomFit_Click(object sender, RoutedEventArgs e) => FitToWindow();

    // Fit is an actual stop within the supported zoom range, not a hardcoded 100% label.
    private void ZoomStep(int direction)
    {
        if (_imageWidth <= 0) return;
        var fit = Math.Round(_fitScale * 100);
        var stops = new[] { 5d, 10, 15, 25, 33, 50, 67, 75, 100, 125, 150, 200, 250, 300, 400, 500, 600, 700, 800, fit }
            .Where(p => p >= ZoomSlider.Minimum && p <= ZoomSlider.Maximum).Distinct().OrderBy(p => p).ToArray();
        var next = direction > 0
            ? stops.FirstOrDefault(p => p > _currentPercent + 0.5, stops[^1])
            : stops.LastOrDefault(p => p < _currentPercent - 0.5, stops[0]);
        if (Math.Abs(next - fit) < 0.5) FitToWindow();
        else ChangeZoom(next);
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomStep(1);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomStep(-1);

    private async Task NavigateAsync(int direction)
    {
        if (!_ready || _navigating || direction is not (-1 or 1)) return;
        var next = _offset + direction;
        if (next < 0 || next >= _total) return;
        _navigating = true;
        try
        {
            EndPhotoPan();
            StopVideo();
            _slideDirection = direction;
            _offset = next;
            await ShowCurrentAsync();
        }
        finally { _navigating = false; }
    }

    private async void Previous_Click(object sender, RoutedEventArgs e) => await NavigateAsync(-1);
    private async void Next_Click(object sender, RoutedEventArgs e) => await NavigateAsync(1);
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void FilmstripToggle_Click(object sender, RoutedEventArgs e) => ToggleFilmstrip();

    private static Storyboard AnimatePanel(UIElement target, bool appearing,
        double horizontalOffset, double verticalOffset, int durationMs,
        Action? onCompleted = null)
    {
        var transform = target.RenderTransform as TranslateTransform;
        if (transform is null)
        {
            transform = new TranslateTransform();
            target.RenderTransform = transform;
        }

        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var storyboard = new Storyboard();

        var opacity = new DoubleAnimation
        {
            From = appearing ? 0 : 1, To = appearing ? 1 : 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
            EasingFunction = easing
        };
        Storyboard.SetTarget(opacity, target);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        storyboard.Children.Add(opacity);

        var x = new DoubleAnimation
        {
            From = appearing ? horizontalOffset : 0,
            To = appearing ? 0 : horizontalOffset,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
            EasingFunction = easing
        };
        Storyboard.SetTarget(x, transform);
        Storyboard.SetTargetProperty(x, "X");
        storyboard.Children.Add(x);

        var y = new DoubleAnimation
        {
            From = appearing ? verticalOffset : 0,
            To = appearing ? 0 : verticalOffset,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
            EasingFunction = easing
        };
        Storyboard.SetTarget(y, transform);
        Storyboard.SetTargetProperty(y, "Y");
        storyboard.Children.Add(y);

        if (onCompleted is not null)
            storyboard.Completed += (_, _) => onCompleted();
        storyboard.Begin();
        return storyboard;
    }

    private void SlidePhotoFromSide()
    {
        _imageSlide?.Stop();
        var direction = _slideDirection;
        _slideDirection = 0;
        if (direction == 0 || !_ready) return;

        // A restrained sideways movement, without photo zoom/fade transitions.
        var transform = FullImage.RenderTransform as TranslateTransform;
        if (transform is null)
        {
            transform = new TranslateTransform();
            FullImage.RenderTransform = transform;
        }

        var slide = new DoubleAnimation
        {
            From = direction > 0 ? 22d : -22d,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(130)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "X");
        var animation = new Storyboard();
        animation.Children.Add(slide);
        _imageSlide = animation;
        animation.Begin();
    }

    private void ToggleFilmstrip()
    {
        _filmstripVisible = !_filmstripVisible;
        var showing = _filmstripVisible;
        _filmstripAnimation?.Stop();

        if (showing)
        {
            FilmstripRow.Height = new GridLength(90);
            FilmstripBorder.Visibility = Visibility.Visible;
            _filmstripAnimation = AnimatePanel(FilmstripBorder, true,
                0, 18, 190);
        }
        else
        {
            _filmstripAnimation = AnimatePanel(FilmstripBorder, false,
                0, 18, 160, () =>
                {
                    if (_filmstripVisible) return;
                    FilmstripBorder.Visibility = Visibility.Collapsed;
                    FilmstripRow.Height = new GridLength(0);
                });
        }
        ViewerPreferences.SaveFilmstrip(showing);
        UpdateFilmstripLabels();
    }

    private void UpdateFilmstripLabels()
    {
        FilmstripButton.Content = _filmstripVisible ? "Pasek ✓ (F)" : "Pasek (F)";
        BottomFilmstripIcon.Glyph = _filmstripVisible ? "\uE70D" : "\uE70E";
    }

    private void DetailsToggle_Click(object sender, RoutedEventArgs e)
    {
        _detailsVisible = !_detailsVisible;
        var showing = _detailsVisible;
        _detailsAnimation?.Stop();

        if (showing)
        {
            DetailsPaneColumn.Width = new GridLength(290);
            DetailsPane.Visibility = Visibility.Visible;
            _detailsAnimation = AnimatePanel(DetailsPane, true,
                26, 0, 190);
        }
        else
        {
            _detailsAnimation = AnimatePanel(DetailsPane, false,
                26, 0, 160, () =>
                {
                    if (_detailsVisible) return;
                    DetailsPane.Visibility = Visibility.Collapsed;
                    DetailsPaneColumn.Width = new GridLength(0);
                });
        }
        DetailsButton.Content = showing ? "ⓘ Szczegóły ✓" : "ⓘ Szczegóły";
    }

    private async void Filmstrip_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (!_ready || _suppressFilmstrip || _navigating ||
            e.ClickedItem is not MediaRow clicked) return;
        var index = _currentPage.IndexOf(clicked);
        if (index < 0) return;
        var requested = (_offset / PageSize) * PageSize + index;
        if (requested == _offset || requested >= _total) return;
        _navigating = true;
        try
        {
            EndPhotoPan();
            StopVideo();
            _slideDirection = requested > _offset ? 1 : -1;
            _offset = requested;
            await ShowCurrentAsync();
        }
        finally { _navigating = false; }
    }

    private void Filmstrip_ContainerContentChanging(
        ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (!e.InRecycleQueue && e.Item is MediaRow row)
            row.EnsureThumbnail(_thumbnailCache, _dispatcher, foreground: true);
    }

    private async void Favorite_Click(object sender, RoutedEventArgs e) => await ToggleFavoriteAsync();

    private async Task ToggleFavoriteAsync()
    {
        if (!_ready || _navigating || _selectedMediaId <= 0) return;
        var mediaId = _selectedMediaId;
        _navigating = true;
        FavoriteButton.IsEnabled = false;
        try
        {
            if (!_writeConfirmed)
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = ViewerRoot.XamlRoot,
                    Title = "Zmiana metadanych pliku",
                    Content = "Zmiana ulubionych spróbuje zapisać System.Rating w bieżącym pliku. " +
                              "Testuj najpierw na kopiach zdjęć i filmów. Kontynuować?",
                    PrimaryButtonText = "Zmień ulubione",
                    CloseButtonText = "Anuluj",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || !_ready) return;
                _writeConfirmed = true;
            }

            var entry = await _database.GetByIdAsync(mediaId);
            if (entry is null || !_ready || _selectedMediaId != mediaId) return;
            var result = await Task.Run(() => _favorites.SetFavoriteAsync(mediaId, !entry.IsFavorite));
            _onFavoriteChanged(); // a committed write remains valid if the viewer closed
            if (!_ready) return;
            var changed = await _database.GetByIdAsync(mediaId);
            if (!_ready) return;
            if (changed is not null)
            {
                var row = _currentPage.FirstOrDefault(x => x.Entry.Id == changed.Id);
                row?.UpdateEntry(changed);
            }

            // A rating change can also reorder a rating-sorted view.
            if (_context.FavoritesOnly ||
                _context.SortKey.StartsWith("favorites", StringComparison.Ordinal) ||
                _context.SortKey.StartsWith("rating", StringComparison.Ordinal))
            {
                _loadedPageStart = -1;
                _total = await _database.CountFilteredAsync(_context.SourceId, _context.FavoritesOnly,
                    _context.Search, folderPath: _context.FolderPath);
                if (!_ready) return;
                if (_total == 0)
                {
                    _selectedMediaId = 0;
                    Close();
                    return;
                }
                _offset = Math.Min(_offset, _total - 1);
                await ShowCurrentAsync();
            }
            else if (changed is not null)
            {
                // Metadata-only refresh must not reset photo zoom or restart a film.
                FavoriteButton.Content = changed.IsFavorite ? "♥ W ulubionych (L)" : "♡ Dodaj do ulubionych (L)";
                DetailsRatingText.Text = changed.FileRating.HasValue
                    ? $"Klasyfikacja: {FavoriteRatingPolicy.ToStars(changed.FileRating.Value)} ★ ({changed.FileRating}/99)"
                    : "Klasyfikacja: brak / nieodczytana";
            }

            if (_ready)
                ImageMessage.Text = result.StoredInFile ? "System.Rating zapisany i zweryfikowany."
                    : "Ulubione zapisano w SQLite, zapis do pliku nie powiódł się: " + result.Error;
        }
        catch (Exception ex)
        {
            if (_ready) ImageMessage.Text = "Błąd ulubionych: " + ex.Message;
        }
        finally
        {
            _navigating = false;
            if (_ready) FavoriteButton.IsEnabled = _selectedMediaId > 0;
        }
    }

    private void Viewer_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_ready) return;
        // Sliders retain arrow-key control; other arrow keys navigate media.
        if (_isVideo && e.Key != VirtualKey.Escape &&
            (e.Handled || ((e.Key is VirtualKey.Left or VirtualKey.Right) &&
                IsInsideVideoSlider(e.OriginalSource as DependencyObject)))) return;
        switch (e.Key)
        {
            case VirtualKey.Escape:
                Close();
                e.Handled = true;
                break;
            case VirtualKey.F:
                ToggleFilmstrip();
                e.Handled = true;
                break;
            case VirtualKey.L:
                _ = ToggleFavoriteAsync();
                e.Handled = true;
                break;
            case VirtualKey.Left:
                _ = NavigateAsync(-1);
                e.Handled = true;
                break;
            case VirtualKey.Right:
                _ = NavigateAsync(1);
                e.Handled = true;
                break;
            case VirtualKey.Add:
                if (ControlPressed())
                {
                    ZoomStep(1);
                    e.Handled = true;
                }
                break;
            case VirtualKey.Subtract:
                if (ControlPressed())
                {
                    ZoomStep(-1);
                    e.Handled = true;
                }
                break;
            case VirtualKey.NumberPad0:
                if (ControlPressed())
                {
                    ResetZoom();
                    e.Handled = true;
                }
                break;
        }
    }

    private bool IsInsideVideoSlider(DependencyObject? element)
    {
        while (element is UIElement)
        {
            if (ReferenceEquals(element, VideoSeekSlider) || ReferenceEquals(element, VideoVolumeSlider)) return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    private static bool ControlPressed()
    {
        var state = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Control);
        return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
    }

    private void Viewer_MouseWheel(object sender, PointerRoutedEventArgs e)
    {
        if (!_ready) return;
        // Keep wheel input over video sliders local; the video surface itself
        // navigates exactly like a photo. Never change source during a drag.
        if (_panPointer is not null || _videoSeekPointerId.HasValue) { e.Handled = true; return; }
        if (_isVideo && IsInsideVideoSlider(e.OriginalSource as DependencyObject)) return;
        var delta = e.GetCurrentPoint(PhotoSurface).Properties.MouseWheelDelta;
        if (delta != 0)
        {
            _ = NavigateAsync(delta > 0 ? -1 : 1);
            e.Handled = true;
        }
    }

    private static void FadeButton(Button target, ref Storyboard? running, double opacity)
    {
        // Stop prior animation; otherwise hover-out can replay stale flashes.
        running?.Stop();
        var animation = new DoubleAnimation
        {
            To = opacity,
            Duration = new Duration(TimeSpan.FromMilliseconds(150))
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        running = storyboard;
        storyboard.Begin();
    }

    private void PreviousPointerEntered(object sender, PointerRoutedEventArgs e)
        => FadeButton(PreviousButton, ref _previousFade, 1);
    private void PreviousPointerExited(object sender, PointerRoutedEventArgs e)
        => FadeButton(PreviousButton, ref _previousFade, 0);
    private void NextPointerEntered(object sender, PointerRoutedEventArgs e)
        => FadeButton(NextButton, ref _nextFade, 1);
    private void NextPointerExited(object sender, PointerRoutedEventArgs e)
        => FadeButton(NextButton, ref _nextFade, 0);

    private MediaEntry? DisplayedEntry =>
        _selectedLocalIndex >= 0 && _selectedLocalIndex < _currentPage.Count &&
        (_externalFile || _selectedMediaId > 0) &&
        _currentPage[_selectedLocalIndex].Entry.Id == _selectedMediaId
            ? _currentPage[_selectedLocalIndex].Entry : null;

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || DisplayedEntry is not { } entry) return;
        try
        {
            var package = new DataPackage();
            package.SetText(entry.FullPath);
            Clipboard.SetContent(package);
            ImageMessage.Text = "Skopiowano ścieżkę pliku.";
        }
        catch (Exception ex)
        {
            if (_ready) ImageMessage.Text = "Błąd kopiowania ścieżki: " + ex.Message;
        }
    }

    private void Explorer_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || DisplayedEntry is not { } entry) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + entry.FullPath.Replace("\"", "") + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            if (_ready) ImageMessage.Text = "Nie można otworzyć Eksploratora: " + ex.Message;
        }
    }
}
