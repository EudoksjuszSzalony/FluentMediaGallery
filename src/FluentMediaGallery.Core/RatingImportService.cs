using System.Diagnostics;
using System.Collections.Concurrent;

namespace FluentMediaGallery.Core;

/// <summary>Read-only, resumable import. SQLite is the durable checkpoint.</summary>
public sealed class RatingImportService
{
    private const int QuerySize = 1024;
    private const int CommitSize = 256;
    private const int MinWorkers = 4;
    private const int MaxWorkers = 16;
    private readonly LibraryDatabase _database;
    private readonly Func<string, (bool Success, int? Rating)> _read;

    public RatingImportService(LibraryDatabase database, ShellRatingReader reader)
        : this(database, reader.ReadForImport) { }

    // Injectable reader permits repeatable tests without modifying original media.
    public RatingImportService(LibraryDatabase database,
        Func<string, (bool Success, int? Rating)> read)
    {
        _database = database;
        _read = read;
    }

    private async Task<(int Saved, int Failed)> ReadAndSaveAsync(
        IReadOnlyList<RatingCandidate> candidates, int workers, CancellationToken ct)
    {
        var results = new ConcurrentBag<RatingReadResult>();
        int failed = 0;
        await Parallel.ForEachAsync(candidates, new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = workers
        }, (item, token) =>
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var result = _read(item.Path);
                if (result.Success) results.Add(new RatingReadResult(item, result.Rating));
                else Interlocked.Increment(ref failed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                Debug.WriteLine("Rating read failed: " + ex.Message);
                Interlocked.Increment(ref failed);
            }
            return ValueTask.CompletedTask;
        });
        var saved = await _database.SaveFileRatingsBatchAsync(results.ToArray(), ct);
        return (saved, failed);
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
        long imported = 0, failed = 0;
        var sources = await _database.ListSourcesAsync(ct);
        var workers = MinWorkers;

        void Report()
        {
            var remaining = Math.Max(0, initial.Pending - imported);
            progress?.Report(new RatingImportProgress(initial.Total,
                initial.Total - remaining, imported, remaining, failed,
                imported / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds), workers));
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
                if (!Directory.Exists(source.Root)) continue;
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
                        var result = await ReadAndSaveAsync(chunk, workers, ct);
                        imported += result.Saved;
                        failed += result.Failed;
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
                        if (result.Failed == chunk.Length && !Directory.Exists(source.Root))
                        {
                            unavailable = true;
                            break;
                        }
                    }
                }
                if ((await _database.GetRatingProgressAsync(source.Id, ct)).Pending == 0) break;
            }
        }

        // Recount from durable state (e.g. a favorite was concurrently written).
        var final = await _database.GetRatingProgressAsync(sourceId, ct);
        progress?.Report(new RatingImportProgress(final.Total, final.Total - final.Pending,
            imported, final.Pending, failed,
            imported / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds), workers));
        return new RatingImportResult(imported, final.Pending, failed);
    }
}
