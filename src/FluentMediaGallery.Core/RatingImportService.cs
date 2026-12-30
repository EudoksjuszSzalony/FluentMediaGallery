using System.Diagnostics;
using System.Collections.Concurrent;

namespace FluentMediaGallery.Core;

/// <summary>Read-only, resumable import. SQLite is the durable checkpoint.</summary>
public sealed class RatingImportService
{
    private const int QuerySize = 1024;
    private const int CommitSize = 64;
    private const int MinWorkers = 4;
    private const int MaxWorkers = 16;
    private readonly LibraryDatabase _database;
    private readonly Func<string, (bool Success, int? Rating)> _read;

    public RatingImportService(LibraryDatabase database, ShellRatingReader reader)
        : this(database, reader.ReadForImport) { }

    // Injectable reader permits repeatable tests without modifying original media.
    public RatingImportService(LibraryDatabase database,
        Func<string, (bool Success, int? Rating)> read, TimeSpan? readTimeout = null)
    {
        _database = database;
        _read = read;
        _readTimeout = readTimeout ?? TimeSpan.FromSeconds(20);
    }

    // Native Shell/SMB calls cannot reliably be interrupted. Keep a slot until
    // the actual call returns, even if the caller times out or cancels.
    private readonly SemaphoreSlim _readSlots = new(MaxWorkers, MaxWorkers);
    private readonly TimeSpan _readTimeout;

    private enum ReadState { Completed, TimedOut, Busy }

    private async Task<(ReadState State, T Value)> RunBoundedAsync<T>(Func<T> read, CancellationToken ct)
    {
        await ForegroundMediaPriority.WaitAsync(ct);
        if (!_readSlots.Wait(0)) return (ReadState.Busy, default!);
        var task = Task.Run(() =>
        {
            try { return read(); }
            finally { _readSlots.Release(); }
        });
        // Observe late exceptions even after the caller has stopped waiting.
        _ = task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted |
            TaskContinuationOptions.ExecuteSynchronously);
        try { return (ReadState.Completed, await task.WaitAsync(_readTimeout, ct)); }
        catch (TimeoutException) { return (ReadState.TimedOut, default!); }
    }

    private async Task<(int Saved, int Failed, int TimedOut, int Busy)> ReadAndSaveAsync(
        IReadOnlyList<RatingCandidate> candidates, int workers, CancellationToken ct,
        ConcurrentDictionary<long, string>? deferred = null, Action<string>? heartbeat = null)
    {
        var results = new ConcurrentBag<RatingReadResult>();
        int failed = 0, timedOut = 0, busy = 0;
        await Parallel.ForEachAsync(candidates, new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = workers
        }, async (item, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (deferred?.ContainsKey(item.Id) == true) return;
            await ForegroundMediaPriority.WaitAsync(token);
            heartbeat?.Invoke(item.Path);
            try
            {
                var outcome = await RunBoundedAsync(() => _read(item.Path), token);
                if (outcome.State == ReadState.TimedOut)
                {
                    deferred?.TryAdd(item.Id, item.Path);
                    Interlocked.Increment(ref timedOut);
                    Interlocked.Increment(ref failed);
                }
                else if (outcome.State == ReadState.Busy)
                    Interlocked.Increment(ref busy);
                else if (outcome.Value.Success) results.Add(new RatingReadResult(item, outcome.Value.Rating));
                else Interlocked.Increment(ref failed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                Debug.WriteLine("Rating read failed: " + ex.Message);
                Interlocked.Increment(ref failed);
            }
        });
        var saved = await _database.SaveFileRatingsBatchAsync(results.ToArray(), ct);
        return (saved, failed, timedOut, busy);
    }

    // Compatibility for callers that explicitly ask for a single small batch.
    public async Task<int> ImportNextBatchAsync(int maximum = 64, CancellationToken ct = default,
        long? sourceId = null)
    {
        var candidates = await _database.GetPendingRatingsAsync(maximum, ct, sourceId);
        return (await ReadAndSaveAsync(candidates, MinWorkers, ct)).Saved;
    }

    public async Task<RatingImportResult> ImportPendingAsync(long? sourceId = null,
        IProgress<RatingImportProgress>? progress = null, CancellationToken ct = default)
    {
        var initial = await _database.GetRatingProgressAsync(sourceId, ct);
        var stopwatch = Stopwatch.StartNew();
        long imported = 0, failed = 0, timedOut = 0;
        var deferred = new ConcurrentDictionary<long, string>();
        string? currentPath = null;
        long lastHeartbeat = 0;
        bool saturated = false;
        var sources = await _database.ListSourcesAsync(ct);
        var workers = MinWorkers;

        void Report()
        {
            var remaining = Math.Max(0, initial.Pending - imported);
            progress?.Report(new RatingImportProgress(initial.Total,
                initial.Total - remaining, imported, remaining, failed,
                imported / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds), workers, timedOut, currentPath, deferred.Values.FirstOrDefault()));
        }

        Report();
        foreach (var source in sources.Where(s => !sourceId.HasValue || s.Id == sourceId.Value))
        {
            if ((await _database.GetRatingProgressAsync(source.Id, ct)).Pending == 0) continue;
            workers = MinWorkers;
            double previousRate = 0;
            // Each pass uses a keyset cursor. Failed rows remain pending but cannot
            // starve later files. One bounded retry pass handles transient errors.
            for (int pass = 0; pass < 2; pass++)
            {
                ct.ThrowIfCancellationRequested();
                if (pass > 0) await Task.Delay(TimeSpan.FromSeconds(2), ct);
                currentPath = source.Root;
                Report();
                var root = await RunBoundedAsync(() => Directory.Exists(source.Root), ct);
                if (root.State == ReadState.TimedOut) { timedOut++; failed++; }
                if (root.State == ReadState.Busy) { saturated = true; break; }
                if (root.State != ReadState.Completed || !root.Value) continue;
                long afterId = 0;
                bool unavailable = false;
                while (!unavailable)
                {
                    ct.ThrowIfCancellationRequested();
                    var candidates = await _database.GetPendingRatingsAsync(QuerySize, ct,
                        source.Id, afterId, includeOffline: true);
                    if (candidates.Count == 0) break;

                    foreach (var chunk in candidates.Chunk(CommitSize))
                    {
                        ct.ThrowIfCancellationRequested();
                        var timer = Stopwatch.StartNew();
                        currentPath = chunk[0].Path;
                        Report();
                        var result = await ReadAndSaveAsync(chunk, workers, ct, deferred, path =>
                        {
                            var now = Environment.TickCount64;
                            var old = Interlocked.Read(ref lastHeartbeat);
                            if (now - old < 1000 || Interlocked.CompareExchange(ref lastHeartbeat, now, old) != old) return;
                            currentPath = path;
                            Report();
                        });
                        imported += result.Saved;
                        failed += result.Failed;
                        timedOut += result.TimedOut;
                        afterId = chunk[^1].Id;
                        var rate = result.Saved / Math.Max(0.001, timer.Elapsed.TotalSeconds);
                        // Conservative measured ramp-up, back off on slower/error-heavy reads.
                        if (result.Failed > chunk.Length / 10 ||
                            (previousRate > 0 && rate < previousRate * 0.80))
                            workers = Math.Max(MinWorkers, workers - 2);
                        else if (result.Failed == 0 && (previousRate == 0 || rate >= previousRate * 1.05))
                            workers = Math.Min(MaxWorkers, workers + 2);
                        previousRate = rate;
                        Report();
                        if (result.Busy > 0)
                        {
                            // Do not spin over the entire catalogue when native
                            // calls have saturated the bounded pool.
                            saturated = true;
                            unavailable = true;
                            break;
                        }
                    }
                }
                if (saturated || (await _database.GetRatingProgressAsync(source.Id, ct)).Pending == 0) break;
            }
            if (saturated) break;
        }

        // Recount from durable state (e.g. a favorite was concurrently written).
        var final = await _database.GetRatingProgressAsync(sourceId, ct);
        progress?.Report(new RatingImportProgress(final.Total, final.Total - final.Pending,
            imported, final.Pending, failed,
            imported / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds), workers, timedOut, null, deferred.Values.FirstOrDefault()));
        return new RatingImportResult(imported, final.Pending, failed, timedOut, saturated, deferred.Values.FirstOrDefault());
    }
}
