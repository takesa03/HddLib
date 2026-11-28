# HddLib を開発中のビルドで起動する（カタログはこのフォルダの Data\ を使う）
#   powershell -ExecutionPolicy Bypass -File run.ps1          ← ビルドしてから起動
#   powershell -ExecutionPolicy Bypass -File run.ps1 -NoBuild ← ビルドせずに起動
param([switch]$NoBuild)
$root = $PSScriptRoot
$env:HDDLIB_DATA = Join-Path $root 'Data'
if (-not $NoBuild) {
    # 起動中だと exe を上書きできないので閉じる
    Get-Process HddLib -ErrorAction SilentlyContinue | Stop-Process
    dotnet build (Join-Path $root 'HddLib.App\HddLib.App.csproj') -nologo -v q
    if (-not $?) { Write-Host 'ビルドに失敗しました' -ForegroundColor Red; Read-Host 'Enter で閉じる'; exit 1 }
}
Start-Process (Join-Path $root 'HddLib.App\bin\Debug\net8.0-windows10.0.19041.0\HddLib.exe')