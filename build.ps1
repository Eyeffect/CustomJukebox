param(
    [string]$Configuration = "Release",
    [string]$GamePath
)

$ErrorActionPreference = "Stop"

$root       = Split-Path -Parent $PSCommandPath
$out        = Join-Path $root "build"

function Find-SptRoot {
    param([string]$Given)

    $candidates = @()
    if ($Given) { $candidates += $Given }
    if ($env:SPT_PATH) { $candidates += $env:SPT_PATH }
    $candidates += $root
    $candidates += (Split-Path -Parent $root)
    foreach ($drive in Get-PSDrive -PSProvider FileSystem) {
        foreach ($sub in @("SPT", "SPT-5.0-BE", "Games\SPT", "Games\SPT-5.0-BE", "Games\SPT-5.0")) {
            $candidates += (Join-Path $drive.Root $sub)
        }
    }

    foreach ($c in $candidates) {
        if (-not $c) { continue }
        if (Test-Path (Join-Path $c "SPT_Runtime\SPTarkov.Server.Core.dll")) {
            return (Resolve-Path $c).Path
        }
    }

    throw "SPT folder not found. Pass -GamePath <SPT folder> or set SPT_PATH."
}

function Find-DotNetRuntimeDir {
    $lines = & dotnet --list-runtimes 2>$null | Where-Object { $_ -match '^Microsoft\.NETCore\.App 10\.' }
    if ($lines) {
        $line = $lines | Select-Object -Last 1
        if ($line -match 'Microsoft\.NETCore\.App (\S+) \[(.+)\]') {
            $ver = $Matches[1]
            $base = $Matches[2]
            if ((Split-Path -Leaf $base) -eq "Microsoft.NETCore.App") {
                return (Join-Path $base $ver)
            }
            return (Join-Path (Join-Path $base "shared\Microsoft.NETCore.App") $ver)
        }
    }
    $shared = Join-Path $env:ProgramFiles "dotnet\shared\Microsoft.NETCore.App"
    if (Test-Path $shared) {
        $dir = Get-ChildItem $shared -Directory | Where-Object { $_.Name -match '^10\.' } | Sort-Object Name -Descending | Select-Object -First 1
        if ($dir) { return $dir.FullName }
    }
    throw "Missing .NET 10 runtime. Install the .NET 10 runtime for SPT 5.0."
}

function Find-Csc {
    $lines = & dotnet --list-sdks 2>$null
    foreach ($line in ($lines | Sort-Object -Descending)) {
        if ($line -match '^(\S+) \[(.+)\]$') {
            $csc = Join-Path (Join-Path (Join-Path $Matches[2] $Matches[1]) "Roslyn\bincore") "csc.dll"
            if (Test-Path $csc) { return $csc }
        }
    }
    throw "Missing .NET SDK (Roslyn compiler csc.dll). Install the .NET SDK."
}

$gameRoot   = Find-SptRoot $GamePath
$spt        = Join-Path $gameRoot "SPT_Runtime"
$net10      = Find-DotNetRuntimeDir
$csc        = Find-Csc
$serverSrc  = Join-Path $root "src\CustomJukebox.Server"
$clientSrc  = Join-Path $root "src\CustomJukebox.Client"

if (-not (Test-Path $spt)) { throw "Missing SPT_Runtime: $spt" }

New-Item -ItemType Directory -Force $out | Out-Null

function Invoke-Build {
    param([string]$Out, [string]$Src, [string[]]$References, [string[]]$Shared = @(), [string[]]$Resources = @())

    $args = @(
        $csc,
        "-nologo",
        "-target:library",
        "-langversion:latest",
        "-nullable:disable",
        "-nostdlib+",
        "-optimize+",
        "-deterministic",
        "-out:$Out"
    )

    foreach ($r in $References) { $args += "-r:$r" }
    foreach ($res in $Resources) {
        $name = "CustomJukebox.Client.Resources." + (Split-Path -Leaf $res)
        $args += "-resource:$res,$name"
    }

    $sources = @()
    $sources += Get-ChildItem -Path $Src -Filter *.cs -Recurse | ForEach-Object { $_.FullName }
    foreach ($s in $Shared) { $sources += $s }
    foreach ($s in $sources) { $args += $s }

    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $Out" }
}

# --- Server ---------------------------------------------------------------
$netRefs = Get-ChildItem "$net10\*.dll" | Where-Object {
    try { [void][System.Reflection.AssemblyName]::GetAssemblyName($_.FullName); $true } catch { $false }
} | ForEach-Object { $_.FullName }
$sptRefs = @(
    "$spt\SPTarkov.Server.Core.dll",
    "$spt\SPTarkov.Common.dll",
    "$spt\SPTarkov.DI.dll",
    "$spt\SemanticVersioning.dll",
    "$spt\0Harmony.dll"
)

Invoke-Build `
    -Out (Join-Path $out "CustomJukebox.Server.dll") `
    -Src $serverSrc `
    -Shared @(Join-Path $root "src\Shared\AudioTags.cs") `
    -References ($netRefs + $sptRefs)

# --- Client ---------------------------------------------------------------
$bep = Join-Path $gameRoot "BepInEx"
$clientRefs = @(
    "$bep\core\BepInEx.Core.dll",
    "$bep\core\BepInEx.Unity.IL2CPP.dll",
    "$bep\core\0Harmony.dll",
    "$bep\core\Il2CppInterop.Runtime.dll",
    "$bep\core\Il2CppInterop.Common.dll",
    "$bep\interop\Il2Cppmscorlib.dll",
    "$bep\interop\Il2CppSystem.Core.dll",
    "$bep\interop\Assembly-CSharp.dll",
    "$bep\interop\BitPacking.dll",
    "$bep\interop\ItemComponent.Types.dll",
    "$bep\interop\ItemTemplate.Types.dll",
    "$bep\interop\Comfort.dll",
    "$bep\interop\Diz.Resources.dll",
    "$bep\interop\DependencyManager.dll",
    "$bep\interop\Sirenix.Serialization.dll",
    "$bep\interop\Sirenix.Utilities.dll",
    "$bep\interop\UnityEngine.CoreModule.dll",
    "$bep\interop\UnityEngine.AudioModule.dll",
    "$bep\interop\UnityEngine.UI.dll",
    "$bep\interop\UnityEngine.UIModule.dll",
    "$bep\interop\UnityEngine.TextRenderingModule.dll",
    "$bep\interop\Unity.TextMeshPro.dll",
    "$bep\interop\UnityEngine.UnityWebRequestModule.dll",
    "$bep\interop\UnityEngine.UnityWebRequestAudioModule.dll"
)

Invoke-Build `
    -Out (Join-Path $out "CustomJukebox.Client.dll") `
    -Src $clientSrc `
    -Shared @(Join-Path $root "src\Shared\AudioTags.cs") `
    -Resources @(Get-ChildItem (Join-Path $clientSrc "Resources") -Filter *.bin | ForEach-Object { $_.FullName }) `
    -References ($netRefs + $clientRefs)

Write-Host "Built:" (Get-ChildItem $out -Filter *.dll | Select-Object -ExpandProperty Name) -Separator "`n  "
