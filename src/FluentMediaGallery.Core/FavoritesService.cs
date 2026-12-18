namespace FluentMediaGallery.Core;

/// <summary>
/// File-first durability goal with safe fallback to SQLite for read-only/unsupported formats.
/// Writes are serialized so rapidly toggling a heart cannot interleave writes.
/// </summary>
public sealed class FavoritesService(
    LibraryDatabase database,
    Func<string, (bool Success, int? Rating)> read,
    Func<string, int, RatingWriteResult> writeRating)
{
    public FavoritesService(LibraryDatabase database, ShellRatingReader reader, ShellRatingWriter writer)
        : this(database, reader.ReadForImport, writer.TryWrite) { }

    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public async Task<FavoriteUpdateResult> SetFavoriteAsync(long mediaId, bool favorite,
        CancellationToken ct = default)
    {
        await _writeGate.WaitAsync(ct);
        try
        {
            if (await database.GetByIdAsync(mediaId, ct) is null)
                throw new KeyNotFoundException("Unknown media id: " + mediaId);
            // Persist choice before trying a potentially slow network filesystem write.
            await database.SetFavoriteOverrideAsync(mediaId, favorite, ct);
            return await SynchronizePendingAsync(mediaId, ct);
        }
        finally { _writeGate.Release(); }
    }

    public async Task<int> RetryPendingWritesAsync(int batchSize = 32, CancellationToken ct = default)
    {
        await _writeGate.WaitAsync(ct);
        try
        {
            var items = await database.GetPendingFavoriteWritesAsync(batchSize, ct);
            var successful = 0;
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                var result = await SynchronizePendingAsync(item.Id, ct);
                if (result.StoredInFile) successful++;
            }
            return successful;
        }
        finally { _writeGate.Release(); }
    }

    private async Task<FavoriteUpdateResult> SynchronizePendingAsync(long mediaId, CancellationToken ct)
    {
        var media = await database.GetByIdAsync(mediaId, ct)
            ?? throw new KeyNotFoundException("Unknown media id: " + mediaId);
        if (media.FavoriteOverride is not bool favorite)
            return new(mediaId, media.IsFavorite, false, "No local favorite override.");

        // Keep an existing 5-star file at 5 stars when user marks it as favorite.
        int? currentFileRating = null;
        if (favorite)
        {
            var current = read(media.FullPath);
            if (!current.Success)
            {
                // A failed read is not an unrated file: writing 75 blindly
                // could downgrade an existing five-star classification.
                const string reason = "Cannot read existing System.Rating; file not modified.";
                await database.RecordFavoriteFileWriteErrorAsync(mediaId, favorite, reason, ct);
                return new(mediaId, favorite, false, reason);
            }
            currentFileRating = current.Rating;
        }
        int desired = !favorite ? 1 : currentFileRating is >= 88 and <= 99 ? 99 : 75;
        var write = writeRating(media.FullPath, desired);
        if (write.Success)
        {
            await database.CompleteFavoriteFileWriteAsync(mediaId, favorite, desired, ct);
            return new(mediaId, favorite, true, null);
        }

        var error = write.Error ?? "Could not persist System.Rating to source file.";
        await database.RecordFavoriteFileWriteErrorAsync(mediaId, favorite, error, ct);
        return new(mediaId, favorite, false, error);
    }
}

