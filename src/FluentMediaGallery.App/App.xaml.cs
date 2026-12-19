using FluentMediaGallery.Core;
using Microsoft.UI.Xaml;

namespace FluentMediaGallery.App;

public partial class App : Application
{
    private Window? _mainWindow;

    public App()
    {
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Unpackaged Win32 Open With passes the quoted path on the process
        // command line. No source registration or automatic directory scan.
        var file = Environment.GetCommandLineArgs().Skip(1)
            .FirstOrDefault(arg => MediaFormats.Identify(arg) is not null);
        if (file is not null)
        {
            var snapshot = ExplorerFolderSnapshot.CaptureAsync(file);
            var database = new LibraryDatabase();
            var viewer = new ViewerWindow(database,
                new FavoritesService(database, new ShellRatingReader(), new ShellRatingWriter()),
                new ShellThumbnailCache(), new GalleryViewContext(null, null, false, ""), () => { });
            _mainWindow = viewer;
            viewer.Activate();
            WindowPlacementStore.RestoreAndTrack(viewer);
            await viewer.OpenExternalAsync(file, snapshot);
            return;
        }

        _mainWindow = new MainWindow();
        _mainWindow.Activate();
        WindowPlacementStore.Track(_mainWindow);
    }
}
