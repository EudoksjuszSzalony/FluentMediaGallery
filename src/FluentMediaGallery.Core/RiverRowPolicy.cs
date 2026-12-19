namespace FluentMediaGallery.Core;

public sealed record RiverPlacement(int Index, int Row, double Left, double Width);

/// <summary>Fixed-height, order-preserving packing independent of WinUI.</summary>
public static class RiverRowPolicy
{
    public const double Height = 192;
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
        return result;
    }
}
