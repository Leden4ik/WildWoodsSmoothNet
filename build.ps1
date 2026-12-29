# Собирает мод компилятором Roslyn (csc.dll из NuGet-пакета Microsoft.Net.Compilers.Toolset, .NET SDK не нужен),
# делает архив в release и кладёт dll в BepInEx\plugins игры.
#   .\build.ps1 -Game 'D:\Steam\steamapps\common\Wild Woods' -BepInEx 'D:\dl\BepInEx_win_x64_5.4.23.6' -Csc 'D:\dl\roslyn\tasks\netcore\bincore\csc.dll'
#   -NoDeploy  только собрать, в игру не класть
param(
    [string]$Game = 'I:\SteamLibrary\steamapps\common\Wild Woods',
    [string]$BepInEx = 'H:\soft\_build\dl\bepinex5\x',
    [string]$Csc = 'H:\soft\_build\dl\roslyn\tasks\netcore\bincore\csc.dll',
    [switch]$NoDeploy
)

$ErrorActionPreference = 'Stop'
$Managed = Join-Path $Game 'Wild Woods_Data\Managed'
$BepCore = Join-Path $BepInEx 'BepInEx\core'
$Name = 'WildWoodsSmoothNet'
$Dir = $PSScriptRoot

$gameRefs = 'mscorlib', 'netstandard', 'System', 'System.Core', 'Fusion.Runtime', 'Fusion.Common', 'Fusion.Addons',
    'Fusion.Sockets', 'Fusion.Realtime', 'Photon3Unity3D', 'OctofoxGames.Core.Runtime', 'OctofoxGames.WildWoods.Runtime',
    'UnityEngine', 'UnityEngine.CoreModule', 'UnityEngine.PhysicsModule', 'UnityEngine.IMGUIModule', 'UnityEngine.AnimationModule', 'UnityEngine.AIModule', 'UnityEngine.UnityWebRequestModule',
    'UnityEngine.TextRenderingModule', 'Unity.InputSystem', 'Unity.Localization', 'UnityEngine.UI', 'UnityEngine.UIModule', 'UnityEngine.UIElementsModule', 'Unity.TextMeshPro', 'Unity.ResourceManager', 'com.rlabrecque.steamworks.net', 'NanoSockets', 'TinyTools.TinyUI'
$refs = @($gameRefs | ForEach-Object { Join-Path $Managed "$_.dll" }) + @((Join-Path $BepCore 'BepInEx.dll'), (Join-Path $BepCore '0Harmony.dll'))

$out = Join-Path $Dir "$Name.dll"
$rsp = Join-Path $env:TEMP "$Name.rsp"
$lines = @('-nologo', '-noconfig', '-nostdlib+', '-target:library', '-langversion:9.0', '-unsafe+', '-optimize+', '-deterministic+',
    '-debug-', '-nowarn:CS0618,CS0649,CS0169,CS0414', "-out:`"$out`"") +
    ($refs | ForEach-Object { "-r:`"$_`"" }) +
    (Get-ChildItem $Dir -Filter *.cs | ForEach-Object { "`"$($_.FullName)`"" })
Set-Content -Path $rsp -Value $lines -Encoding UTF8
$log = & dotnet $Csc "@$rsp" 2>&1
$errors = $log | Where-Object { $_ -match ': error ' }
if ($LASTEXITCODE -ne 0 -or $errors) {
    $log | Where-Object { $_ -match 'error|warning' } | Select-Object -First 40 | ForEach-Object { Write-Host $_ }
    throw 'Сборка не прошла'
}
$log | Where-Object { $_ -match ': warning ' } | ForEach-Object { Write-Host $_ -ForegroundColor Yellow }
Write-Host "Собран $out ($((Get-Item $out).Length) байт)"

# Архив для релиза: распаковать в папку игры, там уже и BepInEx, и мод
$bep = $BepInEx
$stage = Join-Path $env:TEMP "$Name-pack"
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path (Join-Path $stage 'BepInEx\plugins') -Force | Out-Null
Copy-Item (Join-Path $bep 'winhttp.dll'), (Join-Path $bep 'doorstop_config.ini'), (Join-Path $bep '.doorstop_version') $stage
Copy-Item (Join-Path $bep 'BepInEx\core') (Join-Path $stage 'BepInEx') -Recurse
Copy-Item $out (Join-Path $stage "BepInEx\plugins\$Name.dll")
New-Item -ItemType Directory -Path (Join-Path $Dir 'release') -Force | Out-Null
$zip = Join-Path $Dir "release\$Name.zip"
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
Remove-Item $stage -Recurse -Force
Write-Host "Архив $zip"

if (-not $NoDeploy) {
    $plugins = Join-Path $Game 'BepInEx\plugins'
    if (-not (Test-Path (Join-Path $Game 'winhttp.dll'))) { throw "В игре не стоит BepInEx: $Game" }
    New-Item -ItemType Directory -Path $plugins -Force | Out-Null
    Copy-Item $out (Join-Path $plugins "$Name.dll") -Force
    Write-Host "Положил в $plugins"
}
