namespace FluentMediaGallery.Core;

/// <summary>Cooperative process-local priority for open media. Never interrupt a native call.</summary>
public static class ForegroundMediaPriority
{
    private static readonly object Gate = new();
    private static int _viewers;
    private static TaskCompletionSource<bool>? _resume;

    public static bool IsActive { get { lock (Gate) return _viewers > 0; } }

    public static IDisposable Enter()
    {
        lock (Gate)
        {
            if (_viewers++ == 0)
                _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new Lease();
        }
    }

    public static async Task WaitAsync(CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Task? wait;
            lock (Gate) wait = _resume?.Task;
            if (wait is null) return;
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private sealed class Lease : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            TaskCompletionSource<bool>? resume = null;
            lock (Gate)
            {
                if (--_viewers == 0)
                {
                    resume = _resume;
                    _resume = null;
                }
            }
            resume?.TrySetResult(true);
        }
    }
}
