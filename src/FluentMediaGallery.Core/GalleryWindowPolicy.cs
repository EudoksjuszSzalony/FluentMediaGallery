namespace FluentMediaGallery.Core;

/// <summary>
/// Memory budget for the gallery's two-way SQLite paging. Only loaded media rows
/// are retained; off-screen thumbnails are discarded when their batch leaves the
/// window. A large library can still be navigated by seeking on the timeline.
/// </summary>
public static class GalleryWindowPolicy
{
    public const int BatchSize = 200;
    public const int MaxRetainedMedia = 800;

    /// <summary>Number of earliest/latest rows to evict in complete batches.</summary>
    public static int TrimExcess(int retained, int incoming)
    {
        if (retained < 0 || incoming < 0)
            throw new ArgumentOutOfRangeException(nameof(retained));
        var excess = (long)retained + incoming - MaxRetainedMedia;
        if (excess <= 0) return 0;
        var chunks = (excess + BatchSize - 1) / BatchSize;
        return checked((int)(chunks * BatchSize));
    }

    /// <summary>Evict complete absolute pages from the tail, including a partial final page.</summary>
    public static int TrimTailExcess(int retained, int incoming)
    {
        if (retained < 0 || incoming < 0)
            throw new ArgumentOutOfRangeException(nameof(retained));
        var excess = (long)retained + incoming - MaxRetainedMedia;
        if (excess <= 0) return 0;
        var partial = retained % BatchSize;
        if (partial > 0 && excess <= partial) return partial;
        var remaining = excess - partial;
        return checked(partial + (int)((remaining + BatchSize - 1) / BatchSize) * BatchSize);
    }

    /// <summary>Prefetch up to two viewports before the relevant edge.</summary>
    public static int PrefetchDirection(double offset, double extent, double viewport, int direction,
        bool hasPrevious, bool hasNext)
    {
        if (!double.IsFinite(offset) || !double.IsFinite(extent) ||
            !double.IsFinite(viewport) || viewport <= 0 || direction == 0) return 0;
        var threshold = 2 * viewport;
        if (direction > 0 && hasNext && extent - offset - viewport <= threshold) return 1;
        if (direction < 0 && hasPrevious && offset <= threshold) return -1;
        return 0;
    }

    public static int PreviousBatchOffset(int currentStart)
        => Math.Max(0, currentStart - BatchSize);
}
