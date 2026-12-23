param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$root       = Split-Path -Parent $PSCommandPath
$spt        = "D:\Games\SPT-5.0-BE\SPT_Runtime"
$net10      = "C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.9"
$csc        = "C:\Program Files\dotnet\sdk\9.0.305\Roslyn\bincore\csc.dll"
$serverSrc  = Join-Path $root "src\CustomJukebox.Server"
$clientSrc  = Join-Path $root "src\CustomJukebox.Client"
$out        = Join-Path $root "build"

if (-not (Test-Path $net10)) { throw "Missing .NET 10 runtime assemblies: $net10" }
if (-not (Test-Path $csc))   { throw "Missing Roslyn compiler: $csc" }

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
$bep = "D:\Games\SPT-5.0-BE\BepInEx"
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

Write-Host "Built:" (Get-ChildItem $out | Select-Object -ExpandProperty Name) -Separator "`n  "
