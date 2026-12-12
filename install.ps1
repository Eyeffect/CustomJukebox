param(
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"

$root   = Split-Path -Parent $PSCommandPath
$build  = Join-Path $root "build"

$gameRoot   = "D:\Games\SPT-5.0-BE"
$serverMod  = Join-Path $gameRoot "SPT_Runtime\user\mods\CustomJukebox"
$clientMod  = Join-Path $gameRoot "BepInEx\plugins\CustomJukebox"
$tracks     = Join-Path $clientMod "tracks"

if (-not $SkipBuild) {
    & (Join-Path $root "build.ps1")
    if ($LASTEXITCODE -ne 0) { throw "Build failed" }
}

New-Item -ItemType Directory -Force $serverMod | Out-Null
New-Item -ItemType Directory -Force $tracks    | Out-Null

Copy-Item (Join-Path $build "CustomJukebox.Server.dll") $serverMod -Force
Copy-Item (Join-Path $build "CustomJukebox.Client.dll") $clientMod -Force

$readme = Join-Path $tracks "PUT YOUR MUSIC HERE.txt"
@"
Drop .mp3, .wav, .flac, .m4a or .wma files into this folder.
Each file becomes a tape you can buy from Ragman (level 1, 15000 RUB).

After adding or removing files, restart BOTH the SPT server and the game.
The tape list is built when the server starts and the audio is decoded when a raid loads.

OGG is not supported: Windows Media Foundation has no Vorbis decoder.
"@ | Set-Content -Path $readme -Encoding UTF8

Write-Host "Server mod : $serverMod"
Write-Host "Client mod : $clientMod"
Write-Host "Tracks     : $tracks"
