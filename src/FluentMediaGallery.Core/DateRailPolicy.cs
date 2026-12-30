namespace FluentMediaGallery.Core;

/// <summary>A zoomable calendar window that follows the visible media without jitter.</summary>
public static class DateRailPolicy
{
    // Ctrl+wheel changes magnification; 0 means the whole library.
    public static readonly int[] Days = [30, 90, 365, 1095, 0];
    public const int DefaultZoom = 1;

    public static (long Minimum, long Maximum) Follow(long minimum, long maximum, long visible,
        int zoom, long previousMinimum = 0, long previousMaximum = 0)
    {
        if (maximum <= minimum) return (minimum, maximum);
        zoom = Math.Clamp(zoom, 0, Days.Length - 1);
        var span = Days[zoom] == 0 ? maximum - minimum :
            Math.Min(maximum - minimum, TimeSpan.FromDays(Days[zoom]).Ticks);
        visible = Math.Clamp(visible, minimum, maximum);
        if (previousMaximum - previousMinimum == span && previousMinimum >= minimum &&
            previousMaximum <= maximum && visible >= previousMinimum && visible <= previousMaximum)
            return (previousMinimum, previousMaximum);
        var start = Math.Clamp(visible - span / 2, minimum, maximum - span);
        return (start, start + span);
    }
}
