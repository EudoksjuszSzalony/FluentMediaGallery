namespace FluentMediaGallery.Core;

/// <summary>Keep the current viewport center on the same image coordinate while zooming.</summary>
public static class CenteredZoomPolicy
{
    public static double Offset(double baseSize, double viewport, double oldOffset, double oldZoom, double newZoom)
    {
        if (baseSize <= 0 || viewport <= 0 || oldZoom <= 0 || newZoom <= 0) return 0;
        var oldExtent = baseSize * oldZoom;
        var newExtent = baseSize * newZoom;
        // A smaller image is centered by ScrollViewer, not aligned to its left edge.
        var center = oldExtent <= viewport ? baseSize / 2 :
            Math.Clamp((oldOffset + viewport / 2) / oldZoom, 0, baseSize);
        return Math.Clamp(center * newZoom - viewport / 2, 0, Math.Max(0, newExtent - viewport));
    }
}
