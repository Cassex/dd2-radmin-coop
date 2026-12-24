param(
    [string]$Configuration = "Release",
    [string]$GameDir = "D:\g\Darkest Dungeon II (2023)\Darkest Dungeon II",
    [switch]$HotReload
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$dotnetExe = "C:\Program Files\dotnet\dotnet.exe"
if (-not (Test-Path -LiteralPath $dotnetExe)) {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $dotnetExe = $cmd.Source } else { throw "dotnet SDK not found." }
}

Write-Host "[1/3] Building Dd2RadminCoop ($Configuration)..." -ForegroundColor Cyan
& $dotnetExe build "$repoRoot\Dd2RadminCoop.sln" -c $Configuration -p:DD2GameDir="$GameDir"
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

Write-Host "[2/3] Running automated tests..." -ForegroundColor Cyan
& $dotnetExe test "$repoRoot\tests\Dd2RadminCoop.Core.Tests\Dd2RadminCoop.Core.Tests.csproj" -c $Configuration --no-build
if ($LASTEXITCODE -ne 0) { throw "dotnet test failed with exit code $LASTEXITCODE" }

$pluginsDir = Join-Path $GameDir "BepInEx\plugins"
$disabledDir = Join-Path $GameDir "BepInEx\plugins_disabled"
$legacyModDir = Join-Path $pluginsDir "Dd2Coop"
$targetDir = Join-Path $pluginsDir "Dd2RadminCoop"
$runtimeDir = Join-Path $targetDir "runtime"

New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
New-Item -ItemType Directory -Force -Path $runtimeDir | Out-Null

$pluginOut = Join-Path $repoRoot "src\Dd2RadminCoop.Plugin\bin\$Configuration\netstandard2.1"
$runtimeOut = Join-Path $repoRoot "src\Dd2RadminCoop.Runtime\bin\$Configuration\netstandard2.1"

if (-not $HotReload) {
    if (Test-Path -LiteralPath $legacyModDir) {
        Write-Host "[3/3] Archiving legacy Dd2Coop 0.1.0 to plugins_disabled\Dd2Coop..." -ForegroundColor Yellow
        New-Item -ItemType Directory -Force -Path $disabledDir | Out-Null
        $archivedTarget = Join-Path $disabledDir "Dd2Coop"
        if (Test-Path -LiteralPath $archivedTarget) {
            Remove-Item -LiteralPath $archivedTarget -Recurse -Force
        }
        Move-Item -LiteralPath $legacyModDir -Destination $archivedTarget
    }

    # Remove stale top-level Core.dll from pre-bootstrapper installs so Mono never resolves it from disk
    $staleTopCore = Join-Path $targetDir "Dd2RadminCoop.Core.dll"
    if (Test-Path -LiteralPath $staleTopCore) {
        Remove-Item -LiteralPath $staleTopCore -Force
    }

    Copy-Item -LiteralPath (Join-Path $pluginOut "Dd2RadminCoop.Plugin.dll") -Destination $targetDir -Force
}
else {
    Write-Host "[3/3] Hot-reload deploy: updating runtime DLLs without touching locked Bootstrapper..." -ForegroundColor Yellow
}

Copy-Item -LiteralPath (Join-Path $runtimeOut "Dd2RadminCoop.Core.dll") -Destination $runtimeDir -Force
Copy-Item -LiteralPath (Join-Path $runtimeOut "Dd2RadminCoop.Runtime.dll") -Destination $runtimeDir -Force

# Atomically update hotreload.stamp AFTER both DLLs are written
$stampValue = "$([DateTime]::UtcNow.ToString('O'))|$([Guid]::NewGuid().ToString('N'))"
$stampPath = Join-Path $runtimeDir "hotreload.stamp"
$stampTmp = "$stampPath.tmp"
[System.IO.File]::WriteAllText($stampTmp, $stampValue, (New-Object System.Text.UTF8Encoding($false)))
Move-Item -LiteralPath $stampTmp -Destination $stampPath -Force

if ($HotReload) {
    Write-Host "Hot-reload payload deployed to: $runtimeDir" -ForegroundColor Green
    Write-Host "Running DD2 windows with Dev Mode + Auto-Reload will reload automatically." -ForegroundColor Cyan
}
else {
    Write-Host "Deployed successfully to: $targetDir (runtime in $runtimeDir)" -ForegroundColor Green
}

Get-ChildItem -LiteralPath $targetDir -Recurse -File | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
