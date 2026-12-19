using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace FluentMediaGallery.App;

/// <summary>Last closed non-minimized window geometry, shared by Explorer and gallery viewers.</summary>
internal static class WindowPlacementStore
{
    public sealed record Placement(int Width, int Height, bool Maximized);
    private static readonly string StatePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FluentMediaGallery", "window-placement.json");

    public static bool IsMaximized(Window window) =>
        window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };

    private static Placement Read()
    {
        try
        {
            if (File.Exists(StatePath))
            {
                var state = JsonSerializer.Deserialize<Placement>(File.ReadAllText(StatePath));
                if (state is { Width: >= 320, Height: >= 240 }) return state;
            }
        }
        catch (Exception ex) { Debug.WriteLine("Window placement: " + ex.Message); }
        return new Placement(1440, 920, false);
    }

    private static void Save(Placement placement)
    {
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            temporary = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(placement));
            File.Move(temporary, StatePath, overwrite: true);
        }
        catch (Exception ex) { Debug.WriteLine("Window placement: " + ex.Message); }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public static void RestoreAndTrack(Window window, bool? maximizeOverride = null)
    {
        var saved = Read();
        var appWindow = window.AppWindow;
        try
        {
            var area = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Nearest);
            var maxWidth = area?.WorkArea.Width ?? 7680;
            var maxHeight = area?.WorkArea.Height ?? 4320;
            appWindow.Resize(new SizeInt32
            {
                Width = Math.Min(Math.Max(320, saved.Width), Math.Max(320, maxWidth)),
                Height = Math.Min(Math.Max(240, saved.Height), Math.Max(240, maxHeight))
            });
            if (appWindow.Presenter is OverlappedPresenter presenter && (maximizeOverride ?? saved.Maximized))
                presenter.Maximize();
        }
        catch (Exception ex) { Debug.WriteLine("Restore window: " + ex.Message); }
        Track(window, saved);
    }

    public static void Track(Window window) => Track(window, Read());

    private static void Track(Window window, Placement fallback)
    {
        var appWindow = window.AppWindow;
        var last = fallback;
        void Capture()
        {
            try
            {
                if (appWindow.Presenter is not OverlappedPresenter presenter) return;
                switch (presenter.State)
                {
                    case OverlappedPresenterState.Restored:
                        var size = appWindow.Size;
                        if (size.Width >= 320 && size.Height >= 240)
                            last = new Placement(size.Width, size.Height, false);
                        break;
                    case OverlappedPresenterState.Maximized:
                        last = last with { Maximized = true };
                        break;
                    // Closing a minimized window should not restore a minimized window next time.
                }
            }
            catch (Exception ex) { Debug.WriteLine("Capture window: " + ex.Message); }
        }
        Capture();
        appWindow.Changed += (_, _) => Capture();
        window.Closed += (_, _) => { Capture(); Save(last); };
    }
}
