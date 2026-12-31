using FluentMediaGallery.Core;

static void Check(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + reason);
    Console.WriteLine("PASS: " + reason);
}

Check(GalleryWindowPolicy.BatchSize == 200, "gallery prefetch batch is 200");
Check(GalleryWindowPolicy.MaxRetainedMedia == 800, "gallery keeps at most four media batches");
Check(GalleryWindowPolicy.TrimExcess(800, 200) == 200,
    "scroll forward evicts the oldest full media batch");
Check(GalleryWindowPolicy.TrimExcess(600, 200) == 0,
    "scroll forward retains batches below bound");
Check(GalleryWindowPolicy.TrimExcess(799, 200) == 200,
    "window pruning happens in full batches");
Check(GalleryWindowPolicy.PreviousBatchOffset(600) == 400 &&
      GalleryWindowPolicy.PreviousBatchOffset(0) == 0,
    "scroll backward never requests a negative SQLite offset");

Check(GalleryWindowPolicy.TrimTailExcess(750, 200) == 150 &&
    GalleryWindowPolicy.TrimTailExcess(800, 200) == 200,
    "reverse prefetch evicts a partial final page without splitting the preceding page");
Check(GalleryWindowPolicy.PrefetchDirection(7000, 10000, 1000, 1, true, true) == 1 &&
    GalleryWindowPolicy.PrefetchDirection(1200, 10000, 1000, -1, true, true) == -1 &&
    GalleryWindowPolicy.PrefetchDirection(1200, 10000, 1000, 1, true, true) == 0 &&
    GalleryWindowPolicy.PrefetchDirection(9000, 10000, 1000, 1, true, false) == 0,
    "directional prefetch before viewport boundary, without automatic reversal");

Check(FavoriteRatingPolicy.IsLegacyFavorite(75), "4-star rating 75 imports as favorite");
Check(FavoriteRatingPolicy.ToStars(75) == 4, "75 raw rating displays four stars");
Check(FavoriteRatingPolicy.ToStars(99) == 5, "99 raw rating displays five stars");
Check(FavoriteRatingPolicy.ToStars(1) == 1, "1 raw rating displays one star");
Check(FavoriteRatingPolicy.IsLegacyFavorite(63), "4-star low boundary 63");
Check(FavoriteRatingPolicy.IsLegacyFavorite(99), "5 stars import as favorites");
Check(FavoriteRatingPolicy.IsLegacyFavorite(88), "5 stars lower bound imports as favorites");
Check(!FavoriteRatingPolicy.IsLegacyFavorite(62), "3 stars not favorite");
Check(!FavoriteRatingPolicy.IsLegacyFavorite(1), "1 star not favorite");
Check(FavoriteRatingPolicy.IsFavorite(true, 1), "override true wins over file");
Check(!FavoriteRatingPolicy.IsFavorite(false, 75), "override false wins over file");
Check(MediaFormats.Identify(@"\\NAS\Photos\video.MKV") == MediaKind.Video, "UNC videos are recognized");
Check(MediaFormats.Identify("segment.ts") is null && MediaFormats.Identify("segment.TS") is null &&
      MediaFormats.Identify("clip.mts") == MediaKind.Video && MediaFormats.Identify("clip.m2ts") == MediaKind.Video,
    "TS fragments excluded case-insensitively without excluding MTS/M2TS");

Check(Math.Abs(CenteredZoomPolicy.Offset(800, 1000, 0, 1, 2) - 300) < 0.001,
    "zoom from centered fit to larger image keeps its center");
Check(Math.Abs(CenteredZoomPolicy.Offset(800, 600, 300, 2, 3) - 600) < 0.001,
    "zoom preserves the currently viewed center after panning");
Check(CenteredZoomPolicy.Offset(800, 1000, 200, 2, 0.5) == 0,
    "zoom out to smaller centered image clamps offset to zero");
var portraitSlots = RiverRowPolicy.Pack(Enumerable.Repeat(9d / 16, 300).ToArray(), 2016);
var portraitRows = portraitSlots.GroupBy(p => p.Row).ToArray();
Check(portraitRows.Length == 24 && portraitRows.Take(portraitRows.Length - 1).All(r => r.Count() == 13),
    "wide river packs 13 portrait tiles per full row, no eight-tile cap or singleton rows");
Check(portraitSlots.Select(p => p.Index).SequenceEqual(Enumerable.Range(0, 300)) &&
      portraitSlots.All(p => p.Left + p.Width <= 2016.001),
    "river preserves order and never overflows available width");
Check(portraitRows.All(row => Math.Abs(row.First().Left - (2016 - row.Last().Left - row.Last().Width)) < 0.0001),
    "all river rows including the final partial row have equal side margins");
var variedSlots = RiverRowPolicy.Pack(new[] { 9d / 16, 1d, 16d / 9, 40d, 1d / 10 }, 1000);
Check(Math.Abs(variedSlots[0].Width / RiverRowPolicy.Height - 9d / 16) < 0.00001 &&
      variedSlots[1].Width == RiverRowPolicy.Height &&
      Math.Abs(variedSlots[2].Width / RiverRowPolicy.Height - 16d / 9) < 0.00001 &&
      variedSlots[3].Width == 1000,
    "river respects portrait, square, landscape and fits extreme panoramas");

// Calendar rail follows the actual visible date, preserves zoom between scrolls,
 // and clamps to the indexed range at either end.
var railToday = new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc).Ticks;
var railOldest = railToday - TimeSpan.FromDays(1000).Ticks;
var rail = DateRailPolicy.Follow(railOldest, railToday, railToday, DateRailPolicy.DefaultZoom);
Check(rail.Maximum == railToday && rail.Maximum - rail.Minimum == TimeSpan.FromDays(90).Ticks,
    "date rail initially shows the newest 90 days");
Check(DateRailPolicy.Follow(railOldest, railToday, railToday - TimeSpan.FromDays(1).Ticks,
    DateRailPolicy.DefaultZoom, rail.Minimum, rail.Maximum) == rail,
    "date rail remains stable while the visible media is in range");
var earlierRail = DateRailPolicy.Follow(railOldest, railToday, railOldest,
    DateRailPolicy.DefaultZoom, rail.Minimum, rail.Maximum);
Check(earlierRail.Minimum == railOldest && earlierRail.Maximum > railOldest,
    "date rail follows a visible date outside the zoomed window");
Check(DateRailPolicy.Follow(railOldest, railToday, railToday, DateRailPolicy.Days.Length - 1) == (railOldest, railToday),
    "date rail full zoom covers all indexed dates");

using (var firstPriority = ForegroundMediaPriority.Enter())
{
    using var secondPriority = ForegroundMediaPriority.Enter();
    var pendingBackground = ForegroundMediaPriority.WaitAsync();
    Check(!pendingBackground.IsCompleted && ForegroundMediaPriority.IsActive,
        "foreground viewer pauses new background IO");
    firstPriority.Dispose();
    Check(!pendingBackground.IsCompleted, "second viewer retains priority after first closes");
    using var priorityCancel = new CancellationTokenSource();
    var cancelledWait = ForegroundMediaPriority.WaitAsync(priorityCancel.Token);
    priorityCancel.Cancel();
    try { await cancelledWait; throw new InvalidOperationException("FAIL: priority wait cancellation"); }
    catch (OperationCanceledException) { }
    secondPriority.Dispose();
    await pendingBackground.WaitAsync(TimeSpan.FromSeconds(2));
    Check(!ForegroundMediaPriority.IsActive, "background IO resumes after final viewer closes");
}

var temp = Path.Combine(Path.GetTempPath(), "FluentMediaGallery-Smoke-" + Guid.NewGuid().ToString("N"));
var root = Path.Combine(temp, "Media");
Directory.CreateDirectory(root);
try
{
    var database = new LibraryDatabase(Path.Combine(temp, "state", "library.sqlite"));
    await database.InitializeAsync();
    var source = await database.AddSourceAsync(root);
    File.WriteAllText(Path.Combine(root, "one.jpg"), "fixture");
    File.WriteAllText(Path.Combine(root, "two.mkv"), "fixture");

    // Independent synthetic import database: the first 256 files are
    // inaccessible while later files are readable. No physical media writes.
    var ratingRoot = Path.Combine(temp, "RatingFixtures");
    Directory.CreateDirectory(ratingRoot);
    var ratingDb = new LibraryDatabase(Path.Combine(temp, "ratings", "library.sqlite"));
    await ratingDb.InitializeAsync();
    var ratingSource = await ratingDb.AddSourceAsync(ratingRoot);
    var fixtures = Enumerable.Range(0, 300).Select(i =>
        new MediaFile(Path.Combine(ratingRoot, $"rating-{i:D4}.jpg"),
            $"rating-{i:D4}.jpg", MediaKind.Photo, 100, 1000)).ToArray();
    await ratingDb.UpsertBatchAsync(ratingSource.Id, 1, fixtures);
    await ratingDb.SetSourceStateAsync(ratingSource.Id, true, null, true);
    var firstImport = new RatingImportService(ratingDb, path =>
        (int.Parse(Path.GetFileNameWithoutExtension(path)[7..]) >= 256, (int?)75));
    var interrupted = await firstImport.ImportPendingAsync(ratingSource.Id);
    Check(interrupted.Imported == 44 && interrupted.Remaining == 256,
        "an entirely failed first chunk does not block later ratings");
    var resumedDb = new LibraryDatabase(ratingDb.DatabasePath);
    await resumedDb.InitializeAsync();
    Check((await resumedDb.GetRatingProgressAsync(ratingSource.Id)).Pending == 256,
        "rating progress persists across database reopen");
    int reads = 0;
    var resumed = new RatingImportService(resumedDb, _ =>
    {
        Interlocked.Increment(ref reads);
        return (true, (int?)null); // successfully read, but unrated
    });
    var finished = await resumed.ImportPendingAsync(ratingSource.Id);
    Check(finished.Imported == 256 && finished.Remaining == 0 && reads == 256,
        "resumed import reads only unchecked records, including unrated files");
    Check((await resumedDb.GetPageAsync(0, 300, favoritesOnly: true)).Count == 44,
        "existing four-star import is preserved");
    // A native reader that never returns before its deadline must not block
    // unrelated rows or be recorded as an unrated file.
    var timeoutDb = new LibraryDatabase(Path.Combine(temp, "timeout", "library.sqlite"));
    await timeoutDb.InitializeAsync();
    var timeoutSource = await timeoutDb.AddSourceAsync(ratingRoot);
    await timeoutDb.UpsertBatchAsync(timeoutSource.Id, 1, fixtures.Take(3).ToArray());
    var releaseBlockedReader = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var boundedReader = new RatingImportService(timeoutDb, path =>
    {
        if (path == fixtures[0].FullPath) releaseBlockedReader.Task.GetAwaiter().GetResult();
        return (true, (int?)75);
    }, TimeSpan.FromSeconds(1));
    try
    {
        var boundedResult = await boundedReader.ImportPendingAsync(timeoutSource.Id);
        Check(boundedResult.Imported == 2 && boundedResult.Remaining == 1 &&
              boundedResult.TimedOut == 1 && !boundedResult.WorkersBusy,
            "timed-out rating remains pending while other media are saved");
    }
    finally { releaseBlockedReader.TrySetResult(true); }
    Check((await timeoutDb.GetPendingRatingsAsync(sourceId: timeoutSource.Id, includeOffline: true)).Single().Path == fixtures[0].FullPath,
        "late native result cannot overwrite the durable pending state");

    var oldFixture = fixtures[0];
    await resumedDb.UpsertBatchAsync(ratingSource.Id, 2,
        new[] { oldFixture with { LastWriteUtcTicks = 2000 } });
    var newCandidate = (await resumedDb.GetPendingRatingsAsync(sourceId: ratingSource.Id)).Single();
    Check(await resumedDb.SaveFileRatingsBatchAsync(new[]
    {
        new RatingReadResult(newCandidate with { ModifiedUtcTicks = 1000 }, 99)
    }) == 0, "stale rating read cannot overwrite newer file version");
    await resumedDb.SetFavoriteOverrideAsync(newCandidate.Id, true);
    await resumedDb.CompleteFavoriteFileWriteAsync(newCandidate.Id, true, 99);
    Check(await resumedDb.SaveFileRatingsBatchAsync(new[]
    {
        new RatingReadResult(newCandidate, 1)
    }) == 0 && (await resumedDb.GetByIdAsync(newCandidate.Id))?.FileRating == 99,
        "background rating import cannot overwrite a completed favorite write");

    // A failed read cannot prove that a file has no five-star rating.
    int writeCalls = 0;
    var protectedFavorite = new FavoritesService(resumedDb, _ => (false, (int?)null),
        (_, rating) => { writeCalls++; return new RatingWriteResult(true, rating, null); });
    var protectedResult = await protectedFavorite.SetFavoriteAsync(newCandidate.Id, true);
    Check(!protectedResult.StoredInFile && writeCalls == 0 &&
          (await resumedDb.GetFavoriteWriteStateAsync(newCandidate.Id)).Pending &&
          (await resumedDb.GetByIdAsync(newCandidate.Id))?.FileRating == 99,
        "failed pre-read preserves five-star file and leaves local favorite pending");
    var verifiedFavorite = new FavoritesService(resumedDb, _ => (true, (int?)99),
        (_, rating) => { writeCalls++; return new RatingWriteResult(rating == 99, rating, null); });
    Check((await verifiedFavorite.SetFavoriteAsync(newCandidate.Id, true)).StoredInFile &&
          writeCalls == 1, "verified five-star rating stays five stars");

    bool rejectedRelative = false;
    try { await database.RegisterLocationAsync("relative-folder"); }
    catch (ArgumentException) { rejectedRelative = true; }
    Check(rejectedRelative, "registration rejects a relative path instead of indexing the working directory");

    var segmentPath = Path.Combine(root, "segment.TS");
    await File.WriteAllTextAsync(segmentPath, "download fragment");
    var scanner = new DirectoryIndexer(database);
    var scanActivities = new List<ScanActivity>();
    var scan = await scanner.ScanAsync(source, activity: new InlineProgress<ScanActivity>(scanActivities.Add));
    Check(scanActivities.Any(p => p.Stage == "Sprawdzanie dostępności") &&
          scanActivities.Any(p => p.Stage == "Weryfikacja i zapis stanu" && p.Scanned == 2),
          "full scanner publishes location and progress stages");
    Check(scan.Completed && scan.Discovered == 2, "initial scan stores photo and video");
    Check(scan.Changed == 2 && scan.Missing == 0, "initial scan inserts only discovered media");
    var fragmentEvent = await scanner.ScanChangesAsync(source, new[] { segmentPath });
    Check(fragmentEvent.Completed && fragmentEvent.Changed == 0 &&
          await database.CountMediaAsync() == 2 && File.Exists(segmentPath),
        "targeted scan ignores TS fragments without deleting the original");
    Check(await database.UpsertBatchAsync(source.Id, 1, new[]
    {
        new MediaFile(segmentPath, "segment.TS", MediaKind.Video, 17, 1000)
    }) == 0, "direct index upsert cannot restore an excluded TS fragment");
    var unchanged = await scanner.ScanAsync(source);
    Check(unchanged.Completed && unchanged.Discovered == 2 && unchanged.Changed == 0 && unchanged.Missing == 0,
        "unchanged full scan performs no media writes");
    var monitorFixtureDirectory = Path.Combine(root, "MonitorFixture");
    Directory.CreateDirectory(monitorFixtureDirectory);
    var incomingFile = Path.Combine(monitorFixtureDirectory, "new.jpg");
    await File.WriteAllBytesAsync(incomingFile, new byte[] { 1, 2, 3 });
    var targeted = await scanner.ScanChangesAsync(source, new[] { monitorFixtureDirectory, incomingFile });
    Check(targeted.Changed == 1 && await database.CountMediaAsync() == 3,
        "targeted directory/file notifications discover new media without duplicates");
    Check((await scanner.ScanChangesAsync(source, new[] { incomingFile })).Changed == 0,
        "duplicate watcher notification does not rewrite an unchanged row");
    await File.AppendAllTextAsync(incomingFile, "changed");
    Check((await scanner.ScanChangesAsync(source, new[] { incomingFile })).Changed == 1,
        "targeted scan updates changed file metadata");
    File.Delete(incomingFile);
    var vanished = await scanner.ScanChangesAsync(source, new[] { incomingFile });
    Check(vanished.RequiresReconcile && await database.CountMediaAsync() == 3,
        "missing event path does not immediately mark media missing");
    var reconciled = await scanner.ScanAsync(source);
    Check(reconciled.Completed && reconciled.Missing == 1 && await database.CountMediaAsync() == 2,
        "complete traversal reconciles only the unseen active record");
    Directory.Delete(monitorFixtureDirectory);
    using (var monitor = new AutoLibraryMonitor(scanner))
    {
        var startup = await monitor.CheckAsync(new[] { source }, CancellationToken.None);
        Check(startup is { Completed: true, Changed: 0 },
            "monitor performs a safe startup reconciliation for registered sources");
    }
    Check(await database.CountMediaAsync() == 2, "two indexed media");
    var range = await database.GetDateRangeAsync(sourceId: source.Id);
    Check(range.Maximum >= range.Minimum && range.Maximum > 0,
        "gallery timeline range comes from indexed dates");
    Check((await database.GetDateRangeAsync(sourceId: -123)).Maximum == 0,
        "empty gallery timeline reports no dates");
    Check((await database.GetPendingRatingsAsync(sourceId: source.Id)).Count == 2,
        "source-scoped pending rating import includes both files");
    Check((await database.GetPendingRatingsAsync(sourceId: -999)).Count == 0,
        "source-scoped rating import excludes another source");
    Check(await database.CountFilteredAsync(sourceId: source.Id) == 2,
        "source filter returns both indexed files");
    Check(await database.CountFilteredAsync(sourceId: -999) == 0,
        "non-existent source is empty");
    Check((await database.GetPageAsync(0, 100, sourceId: source.Id)).Count == 2,
        "paged source filter works");
    await database.SetViewPreferenceAsync("folder:" + root, "name-desc", "river");
    var prefs = await database.GetViewPreferenceAsync("folder:" + root);
    Check(prefs.SortKey == "name-desc" && prefs.LayoutKey == "river", "sort/layout preference persists");
    Check((await database.GetViewPreferenceAsync("folder:" + root + "\\other")).SortKey == "modified-desc",
        "nested folder has independent default sort");
    Check((await database.GetPageAsync(0, 100, sourceId: source.Id, sortKey: "name-desc"))[0].Name == "two.mkv",
        "name-desc ordering works");
    Check((await database.GetPageAsync(0, 100, sourceId: source.Id, sortKey: "name-asc"))[0].Name == "one.jpg",
        "name-asc ordering works");
    Check((await database.GetPageAsync(0, 100, sourceId: -999)).Count == 0,
        "paged source exclusion works");
    Check(await database.CountFilteredAsync(search: "one") == 1,
        "filtered count follows search");
    var firstPage = await database.GetPageAsync(0, 100);
    var photo = firstPage.Single(x => x.Name == "one.jpg");
    Check((await database.GetByPathAsync(photo.FullPath))?.Id == photo.Id &&
        await database.GetByPathAsync(Path.Combine(root, "unindexed.jpg")) is null,
        "Explorer lookup resolves only registered media without adding entries");
    var externalPage = await database.GetByPathsAsync(new[] { photo.FullPath.ToUpperInvariant(), Path.Combine(root, "unindexed.jpg") });
    Check(externalPage.Count == 1 && externalPage[0].Id == photo.Id,
        "bounded external page metadata lookup is case insensitive and does not add files");
    Check(photo.PixelWidth == 0 && photo.PixelHeight == 0,
        "dimensions start uncached without source file decoding");
    Check(await database.CacheImageDimensionsAsync(new[]
    {
        new MediaDimension(photo.Id, photo.LastWriteUtcTicks - 1, photo.Size, 1920, 1080),
        new MediaDimension(photo.Id, photo.LastWriteUtcTicks, photo.Size, 1920, 1080)
    }) == 1, "stale dimension probes are rejected");
    Check((await database.GetByIdAsync(photo.Id))?.PixelWidth == 1920,
        "image width and height cached in SQLite");
    Check((await database.GetPageAsync(0, 100)).Single(x => x.Id == photo.Id).PixelHeight == 1080,
        "gallery pagination returns persisted dimensions");
    await scanner.ScanAsync(source);
    Check((await database.GetByIdAsync(photo.Id))?.PixelWidth == 1920,
        "unchanged rescan preserves cached image dimensions");

    await database.SetFavoriteOverrideAsync(photo.Id, true);
    Check((await database.GetPageAsync(0, 100, favoritesOnly: true)).Count == 1, "favorite override persists");
    Check(await database.CountFilteredAsync(favoritesOnly: true) == 1,
        "filtered favorites count follows override");
    Check((await database.GetFavoriteWriteStateAsync(photo.Id)).Pending, "metadata write queued");
    await database.RecordFavoriteFileWriteErrorAsync(photo.Id, true, "not writable");
    Check((await database.GetFavoriteWriteStateAsync(photo.Id)).Error == "not writable",
        "metadata error is retained without losing favorite");
    Check((await database.GetPendingFavoriteWritesAsync()).Count == 1, "pending metadata synchronization tracked");
    await database.CompleteFavoriteFileWriteAsync(photo.Id, true, 99);
    Check(!(await database.GetFavoriteWriteStateAsync(photo.Id)).Pending, "success clears pending metadata");
    Check((await database.GetByIdAsync(photo.Id))?.FileRating == 99, "5-star rating stored in index");
    await database.SetFavoriteOverrideAsync(photo.Id, null);
    Check((await database.GetPageAsync(0, 100, favoritesOnly: true)).Count == 1,
        "five-star unoverridden file appears in favorites filter");
    await database.SetFavoriteOverrideAsync(photo.Id, true);
    await database.CompleteFavoriteFileWriteAsync(photo.Id, true, 99);
    Check((await database.GetPageAsync(0, 100, search: "one")).Count == 1, "search works");

    var dbReopened = new LibraryDatabase(database.DatabasePath);
    await dbReopened.InitializeAsync();
    Check((await dbReopened.GetPageAsync(0, 100, favoritesOnly: true)).Count == 1, "restart retains favorite without rescan");
    await dbReopened.SetFavoriteOverrideAsync(photo.Id, false);
    Check((await dbReopened.GetPageAsync(0, 100, favoritesOnly: true)).Count == 0, "unfavorite overrides 5-star file");
    await dbReopened.CompleteFavoriteFileWriteAsync(photo.Id, false, 1);
    Check((await dbReopened.GetByIdAsync(photo.Id))?.FileRating == 1, "unfavorite stores 1 star");
    await dbReopened.SetFavoriteOverrideAsync(photo.Id, null);
    Check((await dbReopened.GetByIdAsync(photo.Id))?.IsFavorite == false, "clear override inherits one-star rating");
    await dbReopened.SetFavoriteOverrideAsync(photo.Id, true);
    await dbReopened.CompleteFavoriteFileWriteAsync(photo.Id, true, 75);

    foreach (var sort in new[] { "modified-desc", "created-asc", "name-asc",
        "rating-desc", "favorites-desc" })
    {
        var ordered = await database.GetPageAsync(0, 100, sourceId: source.Id, sortKey: sort);
        for (int i = 0; i < ordered.Count; i++)
            Check(await database.GetOffsetForMediaIdAsync(ordered[i].Id, sourceId: source.Id,
                sortKey: sort) == i, "media ID offset agrees with pagination: " + sort);
    }
    Check(await database.GetOffsetForMediaIdAsync(photo.Id, search: "nonexistent") is null,
        "media ID offset rejects a file outside the active search");

    // Nested folders are virtual shortcuts: one source, one physical index.
    var nested = Path.Combine(root, "nested");
    Directory.CreateDirectory(nested);
    File.WriteAllText(Path.Combine(nested, "inside.jpg"), "fixture");
    var nestedRegistration = await database.RegisterLocationAsync(nested);
    Check(nestedRegistration.IsShortcut && nestedRegistration.IsNew,
        "adding nested folder creates a shortcut instead of a second source");
    Check((await database.RegisterLocationAsync(nested)).IsShortcut,
        "registering the same nested path stays a shortcut");
    Check((await database.ListSourcesAsync()).Count == 1, "no duplicated index source");
    Check((await database.ListShortcutsAsync()).Count == 1, "shortcut persisted in SQLite");
    await scanner.ScanAsync(source);
    Check((await database.GetIndexedChildFoldersAsync(source.Id, root))
        .Any(p => p.Equals(nested, StringComparison.OrdinalIgnoreCase)), "child folder exists in index");
    Check((await database.GetPageAsync(0, 100, sourceId: source.Id, folderPath: nested)).Count == 1,
        "folder view returns only descendants");
    Check(await database.CountFilteredAsync(sourceId: source.Id, folderPath: nested) == 1,
        "folder count matches folder-filtered pagination");
    Check((await database.GetPageAsync(0, 100, sourceId: source.Id)).Count == 3,
        "shortcut does not duplicate media");
    Directory.Delete(nested, true);
    await scanner.ScanAsync(source);

    File.Delete(Path.Combine(root, "two.mkv"));
    await scanner.ScanAsync(source);
    Check(await database.CountMediaAsync() == 1, "successful rescan marks disappeared video as missing");

    Directory.Delete(root, true);
    var offlineScan = await scanner.ScanAsync(source);
    Check(!offlineScan.Online && !offlineScan.Completed, "offline source reported");
    Check(await database.CountMediaAsync() == 1, "offline source does not wipe catalogue");
    Check((await database.ListSourcesAsync()).Single().IsOnline == false, "source offline status retained");

    Directory.CreateDirectory(root);
    File.WriteAllText(Path.Combine(root, "one.jpg"), "fixture");
    File.WriteAllText(Path.Combine(root, "two.mkv"), "fixture");
    await scanner.ScanAsync(source);
    Check(await database.CountMediaAsync() == 2, "returning offline source reconnects");
    Check((await database.GetPageAsync(0, 100, favoritesOnly: true)).Count == 1, "favorite survives offline and reconnect");

    // Register the parent of existing sources without touching the filesystem.
    var mergeDb = new LibraryDatabase(Path.Combine(temp, "MergeDb", "library.sqlite"));
    await mergeDb.InitializeAsync();
    var mergeRoot = Path.Combine(temp, "MergedMedia");
    var oldA = await mergeDb.AddSourceAsync(Path.Combine(mergeRoot, "A"));
    var oldB = await mergeDb.AddSourceAsync(Path.Combine(mergeRoot, "B"));
    await mergeDb.RegisterLocationAsync(Path.Combine(oldA.Root, "Child"));
    await mergeDb.SetViewPreferenceAsync("source:" + oldA.Id, "rating-desc", "river");
    await mergeDb.UpsertBatchAsync(oldA.Id, 1, new[]
    {
        new MediaFile(Path.Combine(oldA.Root, "a.jpg"), "a.jpg", MediaKind.Photo, 100, 1000)
    });
    await mergeDb.UpsertBatchAsync(oldB.Id, 1, new[]
    {
        new MediaFile(Path.Combine(oldB.Root, "b.jpg"), "b.jpg", MediaKind.Photo, 100, 1000)
    });
    var beforeMerge = (await mergeDb.GetPageAsync(0, 100)).Single(m => m.Name == "a.jpg");
    await mergeDb.SetFavoriteOverrideAsync(beforeMerge.Id, true);
    await mergeDb.CompleteFavoriteFileWriteAsync(beforeMerge.Id, true, 99);
    var merged = await mergeDb.RegisterLocationAsync(mergeRoot);
    var mergedEntries = await mergeDb.GetPageAsync(0, 100, sourceId: merged.SourceId);
    Check(mergedEntries.Count == 2 && (await mergeDb.ListSourcesAsync()).Count == 1,
        "parent registration consolidates sources without duplicate media");
    Check(mergedEntries.Any(m => m.Id == beforeMerge.Id && m.IsFavorite && m.FileRating == 99),
        "consolidation retains media ID, favorite and exact rating");
    Check((await mergeDb.ListShortcutsAsync()).Count == 3 &&
        (await mergeDb.GetViewPreferenceAsync("folder:" + oldA.Root.ToUpperInvariant())).LayoutKey == "river",
        "old roots, nested shortcut and saved layout survive consolidation");
    if (OperatingSystem.IsWindows() && Path.GetPathRoot(temp) is { Length: 3 } volume)
    {
        var whole = await mergeDb.RegisterLocationAsync(volume[..2]);
        Check(whole.FolderPath.Equals(volume, StringComparison.OrdinalIgnoreCase) &&
            (await mergeDb.GetPageAsync(0, 100, sourceId: whole.SourceId)).Count == 2,
            "bare Windows drive letter registers its root and preserves descendant media");
    }

    // A separate read-only fixture for pagination; don't change the favorites
    // or filesystem scans above. SQLite can index media without opening files.

    // Reproduce an older user database WITHOUT the new width/height columns.
    // Check the additive migration before touching any real Dominator library.
    var legacyPath = Path.Combine(temp, "Legacy", "library.sqlite");
    Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
    await using (var legacyConnection =
        new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + legacyPath))
    {
        await legacyConnection.OpenAsync();
        using var cmd = legacyConnection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE media (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source_id INTEGER NOT NULL,
                path TEXT NOT NULL COLLATE NOCASE UNIQUE,
                file_name TEXT NOT NULL,
                kind INTEGER NOT NULL,
                size INTEGER NOT NULL,
                modified_ticks INTEGER NOT NULL,
                created_ticks INTEGER NOT NULL DEFAULT 0,
                seen_generation INTEGER NOT NULL DEFAULT 0,
                missing INTEGER NOT NULL DEFAULT 0,
                rating_raw INTEGER,
                rating_checked INTEGER NOT NULL DEFAULT 0,
                favorite_override INTEGER,
                favorite_write_pending INTEGER NOT NULL DEFAULT 0,
                favorite_write_error TEXT
            );
            INSERT INTO media(source_id,path,file_name,kind,size,modified_ticks,
                created_ticks,missing,rating_raw,rating_checked)
            VALUES(1,$path,'existing.jpg',1,4096,$ticks,0,0,75,1);
            INSERT INTO media(source_id,path,file_name,kind,size,modified_ticks,
                created_ticks,missing,rating_raw,rating_checked,favorite_override)
            VALUES(1,$fragment,'old.TS',2,100,$ticks,0,0,99,1,1);
            """;
        cmd.Parameters.AddWithValue("$path", Path.Combine(temp, "Legacy", "existing.jpg"));
        cmd.Parameters.AddWithValue("$fragment", Path.Combine(temp, "Legacy", "old.TS"));
        cmd.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
        await cmd.ExecuteNonQueryAsync();
    }
    var legacy = new LibraryDatabase(legacyPath);
    await legacy.InitializeAsync();
    var previous = (await legacy.GetPageAsync(0, 100)).Single();
    Check(await legacy.CountMediaAsync() == 1 &&
          await legacy.GetByIdAsync(2) is { FileRating: 99, FavoriteOverride: true },
        "initialization hides legacy TS records while retaining their SQLite metadata");
    Check(previous.Name == "existing.jpg" && previous.IsFavorite &&
          previous.FileRating == 75 && previous.PixelWidth == 0,
        "existing SQLite library migrates without losing original favorites");
    await legacy.CacheImageDimensionsAsync(new[]
    {
        new MediaDimension(previous.Id, previous.LastWriteUtcTicks,
            previous.Size, 1200, 800)
    });
    await legacy.InitializeAsync();
    Check((await legacy.GetByIdAsync(previous.Id)) is
        { PixelWidth: 1200, PixelHeight: 800, IsFavorite: true },
        "additive dimension migration is idempotent and preserves favorites");

    var pagingDb = new LibraryDatabase(Path.Combine(temp, "Paging", "library.sqlite"));
    await pagingDb.InitializeAsync();
    var pagingSource = await pagingDb.AddSourceAsync(Path.Combine(temp, "VirtualMedia"));
    var synthetic = Enumerable.Range(0, 1250).Select(i => new MediaFile(
        Path.Combine(temp, "VirtualMedia", $"{i:0000}.jpg"),
        $"{i:0000}.jpg", MediaKind.Photo, 200 + i,
        new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks + i)).ToArray();
    await pagingDb.UpsertBatchAsync(pagingSource.Id, 1, synthetic);
    var baseTicks = new DateTime(2025, 1, 1, 0, 0, 0,
        DateTimeKind.Utc).Ticks;
    Check(await pagingDb.GetOffsetForDateAsync(baseTicks + 500,
        sourceId: pagingSource.Id) == 749,
        "date rail seeks by real dates in descending sort");
    Check(await pagingDb.GetOffsetForDateAsync(baseTicks + 500,
        ascending: true, sourceId: pagingSource.Id) == 500,
        "date rail seeks by real dates in ascending sort");
    Check(await pagingDb.GetOffsetForDateAsync(baseTicks + 500,
        sourceId: -999) == 0,
        "date rail respects user-selected source scope");

    var head = await pagingDb.GetPageAsync(0, GalleryWindowPolicy.BatchSize);
    var tail = await pagingDb.GetPageAsync(1200, GalleryWindowPolicy.BatchSize);
    Check(head.Count == 200 && head[0].Name == "1249.jpg",
        "paged SQLite browsing starts with newest indexed file");
    Check(tail.Count == 50 && tail[^1].Name == "0000.jpg",
        "partial last batch returns the final media without duplication");
    Check((await pagingDb.GetPageAsync(200, 200))[0].Id != head[0].Id,
        "consecutive pages select distinct indexed media");
    var retained = 0;
    var windowStart = 0;
    for (var loaded = 0; loaded < 1250; loaded += GalleryWindowPolicy.BatchSize)
    {
        var incoming = Math.Min(GalleryWindowPolicy.BatchSize, 1250 - loaded);
        var prune = Math.Min(retained, GalleryWindowPolicy.TrimExcess(retained, incoming));
        windowStart += prune;
        retained += incoming - prune;
        Check(retained <= GalleryWindowPolicy.MaxRetainedMedia,
            "gallery window stays within fixed media memory budget");
    }
    Check(windowStart == 600 && retained == 650 && windowStart + retained == 1250,
        "forward scrolling keeps an exact continuous absolute offset");
    var earlier = GalleryWindowPolicy.PreviousBatchOffset(windowStart);
    Check(earlier == 400 &&
        (await pagingDb.GetPageAsync(earlier, 200)).Count == 200,
        "reverse scrolling reloads an evicted SQLite batch");

    var nasDb = new LibraryDatabase(Path.Combine(temp, "Nas", "library.sqlite"));
    await nasDb.InitializeAsync();
    var nasSource = await nasDb.AddSourceAsync(Path.Combine(temp, "NasMedia"));
    var nasPhoto = new MediaFile(NasWorkerSync.MapPath(nasSource.Root,"sub/photo.jpg"),"photo.jpg",MediaKind.Photo,20,baseTicks,baseTicks-20);
    await nasDb.UpsertBatchAsync(nasSource.Id,1,new[]{nasPhoto});
    var nasEntry = (await nasDb.GetByPathAsync(nasPhoto.FullPath))!;
    await nasDb.SetFavoriteOverrideAsync(nasEntry.Id,true);
    var nasResult = await nasDb.ApplyNasBatchAsync(nasSource.Id,new("mapping","stream",1),
        new[]{nasPhoto with { Size=25 }},Array.Empty<string>(),CancellationToken.None);
    Check(nasResult.Changed==1 && (await nasDb.GetByIdAsync(nasEntry.Id)) is { FavoriteOverride:true, CreatedUtcTicks: var nasCreated } && nasCreated==baseTicks-20,
        "NAS update preserves favorite and original creation date");
    await nasDb.ApplyNasBatchAsync(nasSource.Id,new("mapping","stream",2),Array.Empty<MediaFile>(),new[]{nasPhoto.FullPath},CancellationToken.None);
    Check(await nasDb.CountMediaAsync()==0 && (await nasDb.GetNasCursorAsync(nasSource.Id,CancellationToken.None))?.Sequence==2,
        "NAS missing flag and cursor commit together");
    await nasDb.ApplyNasBatchAsync(nasSource.Id,new("mapping","stream",3),new[]{nasPhoto},Array.Empty<string>(),CancellationToken.None);
    Check((await nasDb.GetByPathAsync(nasPhoto.FullPath))?.FavoriteOverride==true,"NAS reappearance preserves favorite");
    bool nasTraversalRejected=false;
    try { _=NasWorkerSync.MapPath(nasSource.Root,"../outside.jpg"); } catch (InvalidDataException) { nasTraversalRejected=true; }
    Check(nasTraversalRejected,"NAS traversal rejected");

    // Context-menu operations use SQLite only and never delete source files.
    var nasFolder = Path.GetDirectoryName(nasPhoto.FullPath)!;
    Directory.CreateDirectory(nasFolder);
    File.WriteAllText(nasPhoto.FullPath, "original test media");
    var otherSource = await nasDb.AddSourceAsync(Path.Combine(temp, "OtherNasMedia"));
    var otherPhoto = new MediaFile(Path.Combine(otherSource.Root, "keep.jpg"), "keep.jpg", MediaKind.Photo, 10, baseTicks);
    await nasDb.UpsertBatchAsync(otherSource.Id, 1, new[] { otherPhoto });
    Check(await nasDb.PinShortcutAsync(nasSource.Id, nasSource.Root), "registered root can be pinned");
    Check(await nasDb.PinShortcutAsync(nasSource.Id, nasFolder), "descendant can be pinned");
    Check(!await nasDb.PinShortcutAsync(nasSource.Id, nasFolder), "duplicate pin ignored");
    bool foreignPinRejected = false;
    try { await nasDb.PinShortcutAsync(nasSource.Id, otherSource.Root); }
    catch (InvalidOperationException) { foreignPinRejected = true; }
    Check(foreignPinRejected, "cannot pin folder belonging to another source");
    Check((await nasDb.GetIndexedChildFoldersAsync(nasSource.Id, nasSource.Root)).Contains(nasFolder, StringComparer.OrdinalIgnoreCase),
        "pinned root can query its existing indexed children");
    Check(await nasDb.RemoveShortcutAsync(nasSource.Id, nasFolder), "unpin descendant");
    Check((await nasDb.GetByPathAsync(nasPhoto.FullPath))?.FavoriteOverride == true &&
        await nasDb.CountMediaAsync() == 2, "unpin preserves media and local favorites");
    Check(await nasDb.PinShortcutAsync(nasSource.Id, nasFolder), "repin descendant");
    Check(await nasDb.PinShortcutAsync(otherSource.Id, otherSource.Root), "pin unrelated source");
    Check(await nasDb.RemoveSourceAsync(nasSource.Id), "explicitly remove source with NAS cursor and pins");
    Check((await nasDb.ListSourcesAsync()).Single().Id == otherSource.Id &&
        (await nasDb.ListShortcutsAsync()).Single().SourceId == otherSource.Id &&
        await nasDb.GetNasCursorAsync(nasSource.Id, CancellationToken.None) is null &&
        await nasDb.CountMediaAsync() == 1, "source removal clears only its local index, pins and cursor");
    Check(File.ReadAllText(nasPhoto.FullPath) == "original test media", "source removal never deletes original");
    Check(!await nasDb.RemoveSourceAsync(nasSource.Id), "repeated removal is a no-op");
    var removalBackup = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(nasDb.DatabasePath)!,
        "Backups", "RemovedLocations"), "*.sqlite").Single();
    var backupDb = new LibraryDatabase(removalBackup);
    Check((await backupDb.GetByPathAsync(nasPhoto.FullPath))?.FavoriteOverride == true &&
        (await backupDb.GetNasCursorAsync(nasSource.Id, CancellationToken.None))?.Sequence == 3,
        "consistent pre-removal backup preserves local favorite and NAS cursor");


}
finally
{
    // SQLite connection pooling may retain handles briefly. Never fail smoke checks on cleanup.
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try { Directory.Delete(temp, true); } catch (IOException) { }
}
Console.WriteLine("ALL CORE SMOKE TESTS PASSED");


sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
