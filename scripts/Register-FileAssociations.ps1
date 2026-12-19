[CmdletBinding()]
param(
    [string]$ExePath = (Join-Path $PSScriptRoot '..\src\FluentMediaGallery.App\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\FluentMediaGallery.App.exe')
)

& {
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest

    $exe = (Resolve-Path -LiteralPath $ExePath).Path
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
        throw "Build FluentMediaGallery before registering Open With: $exe"
    }
    $extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff','.webp','.heic','.heif','.avif','.dng',
        '.mp4','.m4v','.mov','.mkv','.avi','.wmv','.webm','.mpg','.mpeg','.ts','.mts','.m2ts','.3gp')
    $progId = 'FluentMediaGallery.Media'
    $open = '"{0}" "%1"' -f $exe
    $appKey = 'Software\Classes\Applications\FluentMediaGallery.App.exe'
    $progKey = 'Software\Classes\' + $progId

    function Set-RegistryString([string]$KeyPath, [string]$Name, [string]$Value) {
        $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($KeyPath)
        try {
            if ($null -eq $key) { throw "Cannot create HKCU key: $KeyPath" }
            $key.SetValue($Name, $Value, [Microsoft.Win32.RegistryValueKind]::String)
        }
        finally { if ($null -ne $key) { $key.Dispose() } }
    }

    Set-RegistryString $appKey 'FriendlyAppName' 'FluentMediaGallery'
    Set-RegistryString ($appKey + '\shell\open\command') '' $open
    Set-RegistryString $progKey '' 'FluentMediaGallery — multimedia'
    Set-RegistryString ($progKey + '\DefaultIcon') '' ('"{0}",0' -f $exe)
    Set-RegistryString ($progKey + '\shell\open\command') '' $open
    foreach ($extension in $extensions) {
        Set-RegistryString ($appKey + '\SupportedTypes') $extension ''
        Set-RegistryString ('Software\Classes\' + $extension + '\OpenWithProgids') $progId ''
    }

    # Notify Explorer to refresh its association cache without restarting it.
    if (-not ('FluentMediaGalleryShellNotify' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class FluentMediaGalleryShellNotify {
    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}
'@
    }
    [FluentMediaGalleryShellNotify]::SHChangeNotify(0x08000000, 0, [IntPtr]::Zero, [IntPtr]::Zero)
    Write-Host "PASS: Open With registered in HKCU for $($extensions.Count) media extensions." -ForegroundColor Green
    Write-Host "Default apps were not changed. Registered executable: $exe"
}
