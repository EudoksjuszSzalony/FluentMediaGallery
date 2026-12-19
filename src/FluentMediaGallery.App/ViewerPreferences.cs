using System.Diagnostics;

namespace FluentMediaGallery.App;

internal static class ViewerPreferences
{
    private static readonly string StatePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FluentMediaGallery", "viewer-filmstrip.txt");

    public static bool ReadFilmstrip()
    {
        try { return !File.Exists(StatePath) || File.ReadAllText(StatePath).Trim() != "0"; }
        catch (Exception ex) { Debug.WriteLine("Filmstrip preference: " + ex.Message); return true; }
    }

    public static void SaveFilmstrip(bool visible)
    {
        var temporary = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            File.WriteAllText(temporary, visible ? "1" : "0");
            File.Move(temporary, StatePath, overwrite: true);
        }
        catch (Exception ex) { Debug.WriteLine("Filmstrip preference: " + ex.Message); }
        finally { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
