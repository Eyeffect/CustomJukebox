param(
    [string]$GamePath
)

$ErrorActionPreference = "Stop"
$root    = Split-Path -Parent $PSCommandPath
$build   = Join-Path $root "build"
$dist    = Join-Path $root "dist"
$stage   = Join-Path $dist "stage"

$plugin = Get-Content (Join-Path $root "src\CustomJukebox.Client\JukeboxPlugin.cs") -Raw
$match  = [regex]::Match($plugin, 'BepInPlugin\("com\.eye\.customjukebox",\s*"Custom Jukebox",\s*"([^"]+)"\)')
$version = if ($match.Success) { $match.Groups[1].Value } else { "dev" }

$buildScript = Join-Path $root "build.ps1"
if ($GamePath) {
    & $buildScript -GamePath $GamePath
} else {
    & $buildScript
}
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

Copy-Item (Join-Path $root "README.md") $stage

$clientDir = Join-Path $stage "BepInEx\plugins\CustomJukebox"
$serverDir = Join-Path $stage "SPT_Runtime\user\mods\CustomJukebox"
$tracksDir = Join-Path $clientDir "tracks"
New-Item -ItemType Directory -Force $tracksDir  | Out-Null
New-Item -ItemType Directory -Force $serverDir | Out-Null

Copy-Item (Join-Path $build "CustomJukebox.Client.dll") $clientDir
Copy-Item (Join-Path $build "CustomJukebox.Server.dll") $serverDir

@"
Drop .mp3, .wav, .flac, .m4a or .wma files into this folder.
Each file becomes a tape you can buy from Ragman (level 1, 15000 RUB).

After adding or removing files, restart BOTH the SPT server and the game.

OGG is not supported: Windows Media Foundation has no Vorbis decoder.
"@ | Set-Content -Path (Join-Path $tracksDir "PUT YOUR MUSIC HERE.txt") -Encoding UTF8

$zipPath = Join-Path $dist "CustomJukebox-$version.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::Open($zipPath, "Create")
try {
    Get-ChildItem $stage -Recurse -File | ForEach-Object {
        $rel = $_.FullName.Substring($stage.Length + 1).Replace("\", "/")
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $_.FullName, $rel) | Out-Null
    }
} finally {
    $zip.Dispose()
}
Remove-Item $stage -Recurse -Force

Write-Host "Packaged: $zipPath"
