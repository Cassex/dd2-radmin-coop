param(
    [string]$GameDir = "D:\g\Darkest Dungeon II (2023)\Darkest Dungeon II",
    [int]$Width = 960,
    [int]$Height = 540,
    [int]$PinSeconds = 60,
    [switch]$RestoreSingleInstance
)

$ErrorActionPreference = "Stop"

$exePath = Join-Path $GameDir "Darkest Dungeon II.exe"
$bootCfg = Join-Path $GameDir "Darkest Dungeon II_Data\boot.config"
$bootBak = "$bootCfg.bak"

if (-not (Test-Path $exePath)) {
    throw "Darkest Dungeon II.exe не найден по пути: $exePath"
}

if ($RestoreSingleInstance) {
    if (Test-Path $bootBak) {
        Copy-Item -Force $bootBak $bootCfg
        Write-Host "[OK] Восстановлен оригинальный boot.config (single-instance включён)." -ForegroundColor Green
    } else {
        Write-Host "[INFO] Файл бэкапа $bootBak не найден." -ForegroundColor Yellow
    }
    exit 0
}

# 1) Backup boot.config and disable Unity Force Single Instance
if (Test-Path $bootCfg) {
    if (-not (Test-Path $bootBak)) {
        Copy-Item $bootCfg $bootBak
        Write-Host "[1/3] Сохранён бэкап: $bootBak" -ForegroundColor Cyan
    }

    $lines = Get-Content $bootCfg
    $filtered = $lines | Where-Object { $_ -notmatch '^\s*single-instance\s*=' }
    if ($filtered.Count -ne $lines.Count) {
        Set-Content -Path $bootCfg -Value $filtered -Encoding UTF8
        Write-Host "[1/3] Отключён флаг single-instance в boot.config (вернуть: -RestoreSingleInstance)." -ForegroundColor Green
    } else {
        Write-Host "[1/3] Флаг single-instance уже отключён в boot.config." -ForegroundColor DarkGray
    }
}

# 2) Launch 2 windowed instances (Host + Guest)
$winArgs = "-screen-fullscreen 0 -screen-width $Width -screen-height $Height"
Write-Host "[2/3] Запускаю окно #1 (Хост, ${Width}x${Height})..." -ForegroundColor Yellow
$p1 = Start-Process -FilePath $exePath -WorkingDirectory $GameDir -ArgumentList $winArgs -PassThru
Start-Sleep -Seconds 5

Write-Host "[2/3] Запускаю окно #2 (Гость, ${Width}x${Height})..." -ForegroundColor Yellow
$p2 = Start-Process -FilePath $exePath -WorkingDirectory $GameDir -ArgumentList $winArgs -PassThru

# 3) Keep both windows forced to windowed side-by-side even after DD2 applies FHD settings post-intro
Add-Type @"
using System;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)]
public struct RECT {
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}

public static class Win32WindowHelper {
    public const int GWL_STYLE = -16;
    public const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    public const uint WS_VISIBLE = 0x10000000;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_FRAMECHANGED = 0x0020;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}
"@

function Pin-GameWindow($proc, [int]$x, [int]$y, [int]$w, [int]$h) {
    if ($null -eq $proc -or $proc.HasExited) { return }
    $proc.Refresh()
    $hwnd = $proc.MainWindowHandle
    if ($hwnd -eq [IntPtr]::Zero) { return }

    $rect = New-Object RECT
    if ([Win32WindowHelper]::GetWindowRect($hwnd, [ref]$rect)) {
        $curW = $rect.Right - $rect.Left
        $curH = $rect.Bottom - $rect.Top
        $targetH = $h + 39
        if ([Math]::Abs($curW - $w) -gt 24 -or [Math]::Abs($curH - $targetH) -gt 24 -or [Math]::Abs($rect.Left - $x) -gt 24) {
            [Win32WindowHelper]::SetWindowLong($hwnd, [Win32WindowHelper]::GWL_STYLE, [int]([Win32WindowHelper]::WS_OVERLAPPEDWINDOW -bor [Win32WindowHelper]::WS_VISIBLE)) | Out-Null
            [Win32WindowHelper]::SetWindowPos($hwnd, [IntPtr]::Zero, $x, $y, $w, $targetH, [Win32WindowHelper]::SWP_NOZORDER -bor [Win32WindowHelper]::SWP_FRAMECHANGED) | Out-Null
        }
    }
}

Write-Host ""
Write-Host "[3/3] Удерживаю оба окна рядом (${Width}x${Height}) в течение $PinSeconds сек (после интро DD2 пытается развернуть их до FHD)..." -ForegroundColor Cyan
Write-Host "  * Левое окно  (PID $($p1.Id)): F8 -> Имя 'Host'  -> СОЗДАТЬ КОМНАТУ (ХОСТ)" -ForegroundColor White
Write-Host "  * Правое окно (PID $($p2.Id)): F8 -> Имя 'Guest' -> IP 127.0.0.1 -> Подключиться по IP" -ForegroundColor White
Write-Host "  * Сначала подключи Гостя в Главном меню (включится песочница), затем стартуй в окне Хоста!" -ForegroundColor Green

$deadline = (Get-Date).AddSeconds($PinSeconds)
while ((Get-Date) -lt $deadline) {
    if ($p1.HasExited -and $p2.HasExited) { break }
    Pin-GameWindow $p1 0 80 $Width $Height
    Pin-GameWindow $p2 ($Width + 4) 80 $Width $Height
    Start-Sleep -Milliseconds 700
}

Write-Host "[OK] Окна закреплены рядом. Можно тестировать!" -ForegroundColor Green