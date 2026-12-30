namespace FluentMediaGallery.Core;

public sealed record RiverPlacement(int Index, int Row, double Left, double Width);

/// <summary>Fixed-height, order-preserving packing independent of WinUI.</summary>
public static class RiverRowPolicy
{
    public const double Height = 270;
    public const double Gap = 3;

    public static IReadOnlyList<RiverPlacement> Pack(IReadOnlyList<double> ratios, double width)
    {
        width = double.IsFinite(width) ? Math.Max(1, width) : 1;
        var result = new List<RiverPlacement>(ratios.Count);
        double x = 0;
        var row = 0;
        for (var i = 0; i < ratios.Count; i++)
        {
            var ratio = double.IsFinite(ratios[i]) && ratios[i] > 0 ? ratios[i] : 1;
            var tileWidth = Math.Min(width, Math.Max(1, Height * ratio));
            if (x > 0 && x + tileWidth > width + 0.0001)
            {
                row++;
                x = 0;
            }
            result.Add(new RiverPlacement(i, row, x, tileWidth));
            x += tileWidth + Gap;
        }
        // Each row has the same left/right remainder; no scaling or reordering.
        for (var start = 0; start < result.Count;)
        {
            var end = start + 1;
            while (end < result.Count && result[end].Row == result[start].Row) end++;
            var last = result[end - 1];
            var inset = Math.Max(0, (width - last.Left - last.Width) / 2);
            for (var j = start; j < end; j++) result[j] = result[j] with { Left = result[j].Left + inset };
            start = end;
        }
        return result;
    }
}
