using System.Diagnostics;
using System.Runtime.InteropServices;
using FluentMediaGallery.Core;

namespace FluentMediaGallery.App;

/// <summary>Capture the Shell's actual view order, before activating the viewer.</summary>
public sealed record ExplorerFolderSnapshot(IReadOnlyList<string> Paths, bool IsExplorerOrder)
{
    public static async Task<ExplorerFolderSnapshot> CaptureAsync(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var foreground = GetForegroundWindow();
        var completion = new TaskCompletionSource<string[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.TrySetResult(ReadShellView(fullPath, foreground)); }
            catch (Exception ex)
            {
                Debug.WriteLine("Explorer view order: " + ex.Message);
                completion.TrySetResult(null);
            }
        }) { IsBackground = true, Name = "Explorer view order" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        // Explorer can be unavailable (command line, other launcher, hung shell).
        var finished = await Task.WhenAny(completion.Task, Task.Delay(2500)).ConfigureAwait(false);
        if (finished == completion.Task && (await completion.Task.ConfigureAwait(false)) is { } ordered)
            return new ExplorerFolderSnapshot(ordered, true);

        return await Task.Run(() =>
        {
            var files = new List<string>();
            try
            {
                var folder = Path.GetDirectoryName(fullPath)!;
                foreach (var file in Directory.EnumerateFiles(folder))
                    if (MediaFormats.Identify(file) is not null) files.Add(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine("External folder enumeration: " + ex.Message);
            }
            if (!files.Contains(fullPath, StringComparer.OrdinalIgnoreCase)) files.Add(fullPath);
            files.Sort((a, b) =>
            {
                var comparison = StrCmpLogicalW(Path.GetFileName(a), Path.GetFileName(b));
                return comparison != 0 ? comparison : StringComparer.OrdinalIgnoreCase.Compare(a, b);
            });
            return new ExplorerFolderSnapshot(files.ToArray(), false);
        }).ConfigureAwait(false);
    }

    private static string[]? ReadShellView(string file, IntPtr foreground)
    {
        var folder = Path.GetDirectoryName(file)!;
        var shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType is null) return null;
        object? shell = null, windows = null;
        string[]? unique = null;
        int matching = 0;
        try
        {
            shell = Activator.CreateInstance(shellType);
            if (shell is null) return null;
            windows = ((dynamic)shell).Windows();
            if (windows is null) return null;
            int count = ((dynamic)windows).Count;
            for (int i = 0; i < count; i++)
            {
                object? window = null, document = null, shellFolder = null, self = null;
                try
                {
                    window = ((dynamic)windows).Item(i);
                    if (window is null) continue;
                    document = ((dynamic)window).Document;
                    if (document is null) continue;
                    shellFolder = ((dynamic)document).Folder;
                    self = ((dynamic)shellFolder!).Self;
                    string viewPath = ((dynamic)self!).Path;
                    if (!string.Equals(Path.TrimEndingDirectorySeparator(viewPath),
                            Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase))
                        continue;
                    var ordered = ReadOrderedItems(window, folder);
                    if (ordered is null || !ordered.Contains(file, StringComparer.OrdinalIgnoreCase)) continue;
                    var hwnd = new IntPtr(Convert.ToInt64(((dynamic)window).HWND));
                    if (foreground != IntPtr.Zero && hwnd == foreground) return ordered;
                    unique = ordered;
                    matching++;
                }
                catch (Exception ex) { Debug.WriteLine("Explorer window: " + ex.Message); }
                finally { Release(self); Release(shellFolder); Release(document); Release(window); }
            }
        }
        finally { Release(windows); Release(shell); }
        // Do not guess between several inactive views with different sort orders.
        return matching == 1 ? unique : null;
    }

    private static string[]? ReadOrderedItems(object window, string folder)
    {
        if (window is not IServiceProviderNative provider) return null;
        object? browser = null, view = null, array = null;
        try
        {
            var service = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"); // SID_STopLevelBrowser
            var browserId = typeof(IShellBrowserNative).GUID;
            if (provider.QueryService(ref service, ref browserId, out browser) < 0 ||
                browser is not IShellBrowserNative shellBrowser) return null;
            if (shellBrowser.QueryActiveShellView(out view) < 0 || view is not IFolderViewNative folderView)
                return null;
            var arrayId = typeof(IShellItemArrayNative).GUID;
            // SVGIO_ALLVIEW | SVGIO_FLAG_VIEWORDER (not filesystem enumeration order).
            if (folderView.Items(0x80000002u, ref arrayId, out array) < 0 ||
                array is not IShellItemArrayNative items || items.GetCount(out uint count) < 0)
                return null;
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (uint i = 0; i < count; i++)
            {
                IShellItemNative? item = null;
                IntPtr name = IntPtr.Zero;
                try
                {
                    if (items.GetItemAt(i, out item) < 0 || item is null) return null;
                    if (item.GetAttributes(0x20000000u, out uint attributes) >= 0 && (attributes & 0x20000000u) != 0)
                        continue; // SFGAO_FOLDER
                    if (item.GetDisplayName(0x80058000u, out name) < 0) continue; // SIGDN_FILESYSPATH
                    var path = Marshal.PtrToStringUni(name);
                    if (path is not null && MediaFormats.Identify(path) is not null &&
                        string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase) &&
                        seen.Add(path)) paths.Add(path);
                }
                finally { if (name != IntPtr.Zero) Marshal.FreeCoTaskMem(name); Release(item); }
            }
            return paths.ToArray();
        }
        finally { Release(array); Release(view); Release(browser); }
    }

    private static void Release(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string first, string second);

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProviderNative
    {
        [PreserveSig] int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object? result);
    }

    // Unused slots preserve the SDK interface vtable order. Only the named
    // methods with full signatures are invoked.
    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowserNative
    {
        [PreserveSig] int GetWindow();
        [PreserveSig] int ContextSensitiveHelp();
        [PreserveSig] int InsertMenusSB();
        [PreserveSig] int SetMenuSB();
        [PreserveSig] int RemoveMenusSB();
        [PreserveSig] int SetStatusTextSB();
        [PreserveSig] int EnableModelessSB();
        [PreserveSig] int TranslateAcceleratorSB();
        [PreserveSig] int BrowseObject();
        [PreserveSig] int GetViewStateStream();
        [PreserveSig] int GetControlWindow();
        [PreserveSig] int SendControlMsg();
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out object? view);
    }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderViewNative
    {
        [PreserveSig] int GetCurrentViewMode();
        [PreserveSig] int SetCurrentViewMode();
        [PreserveSig] int GetFolder();
        [PreserveSig] int Item();
        [PreserveSig] int ItemCount();
        [PreserveSig] int Items(uint flags, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object? result);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArrayNative
    {
        [PreserveSig] int BindToHandler();
        [PreserveSig] int GetPropertyStore();
        [PreserveSig] int GetPropertyDescriptionList();
        [PreserveSig] int GetAttributes();
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetItemAt(uint index, out IShellItemNative? item);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemNative
    {
        [PreserveSig] int BindToHandler();
        [PreserveSig] int GetParent();
        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
    }
}
