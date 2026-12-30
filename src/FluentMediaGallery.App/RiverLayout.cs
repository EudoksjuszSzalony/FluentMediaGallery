using System.Collections.Concurrent;
using Windows.Graphics.Imaging;
using Windows.Storage;
using FluentMediaGallery.Core;

namespace FluentMediaGallery.App;

/// <summary>
/// Placement in a virtualized row. Tiles have individual widths and a shared height.
/// </summary>
public sealed record RiverTile(MediaRow Media, double Left, double Top,
    double ImageWidth, double ImageHeight)
{
    public double Width => ImageWidth;
    public double Height => ImageHeight;
}

public sealed record RiverRow(string Header, IReadOnlyList<RiverTile> Tiles,
    double CanvasWidth, double CanvasHeight)
{
    public Microsoft.UI.Xaml.Visibility HeaderVisibility =>
        string.IsNullOrEmpty(Header)
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;
}

public sealed record RiverBuildResult(
    IReadOnlyList<RiverRow> Rows, IReadOnlyList<MediaDimension> DimensionsToCache);

/// <summary>
/// Fixed-height media rows, packed in source order without a tile-count cap.
/// Every normal tile uses its natural aspect ratio; extreme panoramas fit
/// within the available width without cropping.
/// </summary>
public static class RiverLayout
{
    private static readonly ConcurrentDictionary<string, (int Width, int Height)> Ratios =
        new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<RiverRow> Build(IReadOnlyList<MediaRow> items,
        double viewportWidth, string rangeCaption = "")
        => BuildWithDimensions(items, viewportWidth, rangeCaption).Rows;

    public static RiverBuildResult BuildWithDimensions(IReadOnlyList<MediaRow> items,
        double viewportWidth, string rangeCaption = "")
    {
        var result = new List<RiverRow>();
        var width = Math.Max(1, viewportWidth - 16);
        var ratios = items.Select(item => GetRatio(item.Entry)).ToArray();
        foreach (var row in RiverRowPolicy.Pack(ratios, width).GroupBy(p => p.Row))
        {
            var tiles = row.Select(p => new RiverTile(items[p.Index], p.Left, 0,
                p.Width, RiverRowPolicy.Height)).ToArray();
            result.Add(new RiverRow(result.Count == 0 ? rangeCaption : "",
                tiles, width, RiverRowPolicy.Height));
        }
        return new RiverBuildResult(result, Array.Empty<MediaDimension>());
    }

    public static async Task<IReadOnlyList<MediaDimension>> ProbeMissingDimensionsAsync(
        IReadOnlyList<MediaRow> items, CancellationToken ct)
    {
        var result = new List<MediaDimension>();
        foreach (var row in items)
        {
            await ForegroundMediaPriority.WaitAsync(ct);
            var entry = row.Entry;
            if (entry.PixelWidth > 0 && entry.PixelHeight > 0)
                continue;
            var key = entry.FullPath + ":" + entry.LastWriteUtcTicks + ":" + entry.Size;
            if (Ratios.Count > 4096) Ratios.Clear();
            if (!Ratios.TryGetValue(key, out var info))
            {
                try
                {
                    var file = await StorageFile.GetFileFromPathAsync(entry.FullPath);
                    int width, height;
                    if (entry.Kind == MediaKind.Video)
                    {
                        var properties = await file.Properties.GetVideoPropertiesAsync();
                        width = (int)properties.Width;
                        height = (int)properties.Height;
                        // Metadata dimensions are the encoded frame size;
                        // the rotation tells us its display orientation.
                        if (properties.Orientation is Windows.Storage.FileProperties.VideoOrientation.Rotate90
                            or Windows.Storage.FileProperties.VideoOrientation.Rotate270)
                            (width, height) = (height, width);
                    }
                    else
                    {
                        using var stream = await file.OpenReadAsync();
                        var decoder = await BitmapDecoder.CreateAsync(stream);
                        width = (int)decoder.OrientedPixelWidth;
                        height = (int)decoder.OrientedPixelHeight;
                    }
                    if (width > 0 && height > 0)
                    {
                        info = (width, height);
                        Ratios.TryAdd(key, info);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    // Unsupported codec or temporary NAS failure. Keep the
                    // uncropped thumbnail and retry geometry on a future visit.
                }
            }
            ct.ThrowIfCancellationRequested();
            if (info.Width > 0 && info.Height > 0)
                result.Add(new MediaDimension(entry.Id, entry.LastWriteUtcTicks,
                    entry.Size, info.Width, info.Height));
        }
        return result;
    }

    private static double GetRatio(MediaEntry entry)
    {
        if (entry.PixelWidth > 0 && entry.PixelHeight > 0)
            return (double)entry.PixelWidth / entry.PixelHeight;
        // A provisional slot never crops the actual image (Stretch=Uniform).
        return entry.Kind == MediaKind.Video ? 1d : 1.4d;
    }
}
