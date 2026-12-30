using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using FluentMediaGallery.Core;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace FluentMediaGallery.App;

/// <summary>
/// Bounded local PNG thumbnail cache. Extracts Windows Shell thumbnails on background threads,
/// never on UI. Cache only: no writes to any source media.
/// </summary>
public sealed class ShellThumbnailCache
{
    private const long MaxCacheBytes = 2L * 1024 * 1024 * 1024;
    private const int ImageEdge = 320;
    private const uint ThumbnailOnly = 0x00000008;
    private readonly SemaphoreSlim _workers = new(5, 5);
    private readonly SemaphoreSlim _viewerWorkers = new(2, 2);
    private readonly SemaphoreSlim _pruneGuard = new(1, 1);
    private int _created;

    public string CacheRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FluentMediaGallery", "Thumbnails", "v1");

    public async Task<string?> GetOrCreateAsync(MediaEntry item, CancellationToken ct = default, bool foreground = false)
    {
        var cacheKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            item.FullPath.ToUpperInvariant() + "|" + item.Size + "|" + item.LastWriteUtcTicks +
            "|" + ImageEdge + (item.Kind == MediaKind.Photo ? "|full-oriented-v2" : ""))));
        var subfolder = Path.Combine(CacheRoot, cacheKey[..2]);
        var destination = Path.Combine(subfolder, cacheKey + ".png");

        if (File.Exists(destination)) return destination;

        if (!foreground) await ForegroundMediaPriority.WaitAsync(ct).ConfigureAwait(false);
        var workers = foreground ? _viewerWorkers : _workers;
        await workers.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(destination)) return destination;
            if (!foreground) await ForegroundMediaPriority.WaitAsync(ct).ConfigureAwait(false);
            // WaitAsync can complete synchronously on the UI thread.
            // Even File.Exists on a disconnected UNC path can block for seconds.
            var result = await Task.Run(async () =>
            {
                if (!File.Exists(item.FullPath)) return null;
                if (item.Kind == MediaKind.Photo)
                {
                    var full = await ExtractFullPhotoAsync(item.FullPath, subfolder, destination, ct);
                    if (full is not null) return full;
                }
                ct.ThrowIfCancellationRequested();
                return ExtractAndSave(item.FullPath, subfolder, destination);
            }, ct)
                .ConfigureAwait(false);
            if (result is not null && Interlocked.Increment(ref _created) % 128 == 0)
                _ = Task.Run(TrimCacheBestEffort);
            return result;
        }
        finally { workers.Release(); }
    }

    private static async Task<string?> ExtractFullPhotoAsync(string mediaPath, string directory,
        string destination, CancellationToken ct)
    {
        string? temporaryFile = null;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(mediaPath);
            using var input = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(input);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;
            var scale = Math.Min(1d, ImageEdge / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * scale)),
                ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * scale))
            };
            ct.ThrowIfCancellationRequested();
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.ColorManageToSRgb);
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory);
            var folder = await StorageFolder.GetFolderFromPathAsync(directory);
            var temp = await folder.CreateFileAsync(Guid.NewGuid().ToString("N") + ".tmp",
                CreationCollisionOption.FailIfExists);
            temporaryFile = temp.Path;
            using (var output = await temp.OpenAsync(FileAccessMode.ReadWrite))
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync();
            }
            ct.ThrowIfCancellationRequested();
            try { File.Move(temporaryFile, destination); }
            catch (IOException) when (File.Exists(destination)) { }
            return destination;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Fall back to the Windows Shell for formats unsupported by WIC.
            return null;
        }
        finally
        {
            if (temporaryFile is not null)
            {
                try { File.Delete(temporaryFile); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static string? ExtractAndSave(string mediaPath, string directory, string destination)
    {
        IShellItemImageFactory? factory = null;
        IntPtr bitmapHandle = IntPtr.Zero;
        string? temporaryFile = null;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            int hr = SHCreateItemFromParsingName(mediaPath, IntPtr.Zero, ref iid, out factory);
            if (hr < 0 || factory is null) return null;

            hr = factory.GetImage(new ShellSize(ImageEdge, ImageEdge), ThumbnailOnly, out bitmapHandle);
            if (hr < 0 || bitmapHandle == IntPtr.Zero) return null;

            Directory.CreateDirectory(directory);
            temporaryFile = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            using (var picture = Image.FromHbitmap(bitmapHandle))
                picture.Save(temporaryFile, ImageFormat.Png);

            try { File.Move(temporaryFile, destination); }
            catch (IOException) when (File.Exists(destination)) { /* same key generated twice */ }
            return destination;
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or COMException
               or System.Runtime.InteropServices.ExternalException or ArgumentException
               or NotSupportedException)
        {
            return null; // Thumbnail extraction is best effort; original media remains unchanged.
        }
        finally
        {
            if (bitmapHandle != IntPtr.Zero) DeleteObject(bitmapHandle);
            if (factory is not null) Marshal.ReleaseComObject(factory);
            if (temporaryFile is not null)
            {
                try { if (File.Exists(temporaryFile)) File.Delete(temporaryFile); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private void TrimCacheBestEffort()
    {
        if (!_pruneGuard.Wait(0)) return;
        try
        {
            if (!Directory.Exists(CacheRoot) ||
                (File.GetAttributes(CacheRoot) & System.IO.FileAttributes.ReparsePoint) != 0) return;

            // Never descend into junctions or symbolic links in the cache.
            var prefix = Path.GetFullPath(CacheRoot).TrimEnd(Path.DirectorySeparatorChar)
                         + Path.DirectorySeparatorChar;
            var items = Directory.EnumerateFiles(CacheRoot, "*.png", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    AttributesToSkip = System.IO.FileAttributes.ReparsePoint,
                    IgnoreInaccessible = true
                })
                .Select(path => new FileInfo(path))
                .Where(f => f.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                            && (f.Attributes & System.IO.FileAttributes.ReparsePoint) == 0)
                .OrderBy(f => f.LastWriteTimeUtc)
                .ToList();

            long occupied = items.Sum(f => f.Length);
            foreach (var item in items)
            {
                if (occupied <= MaxCacheBytes) break;
                try
                {
                    var length = item.Length;
                    item.Delete();
                    occupied -= length;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally { _pruneGuard.Release(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ShellSize(int width, int height)
    {
        public readonly int Width = width;
        public readonly int Height = height;
    }

    [ComImport]
    [Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(ShellSize size, uint flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr bindContext,
        ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory result);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr bitmap);
}

