param(
    [string]$Configuration = "Release",
    [string]$GameDir = "D:\g\Darkest Dungeon II (2023)\Darkest Dungeon II"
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

if (Test-Path -LiteralPath $legacyModDir) {
    Write-Host "[3/3] Archiving legacy Dd2Coop 0.1.0 to plugins_disabled\Dd2Coop..." -ForegroundColor Yellow
    New-Item -ItemType Directory -Force -Path $disabledDir | Out-Null
    $archivedTarget = Join-Path $disabledDir "Dd2Coop"
    if (Test-Path -LiteralPath $archivedTarget) {
        Remove-Item -LiteralPath $archivedTarget -Recurse -Force
    }
    Move-Item -LiteralPath $legacyModDir -Destination $archivedTarget
}

$targetDir = Join-Path $pluginsDir "Dd2RadminCoop"
New-Item -ItemType Directory -Force -Path $targetDir | Out-Null

$buildOut = Join-Path $repoRoot "src\Dd2RadminCoop.Plugin\bin\$Configuration\netstandard2.1"
Copy-Item -LiteralPath (Join-Path $buildOut "Dd2RadminCoop.Core.dll") -Destination $targetDir -Force
Copy-Item -LiteralPath (Join-Path $buildOut "Dd2RadminCoop.Plugin.dll") -Destination $targetDir -Force

Write-Host "Deployed successfully to: $targetDir" -ForegroundColor Green
Get-ChildItem -LiteralPath $targetDir | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
