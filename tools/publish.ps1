# HddLib の発行
#   publish\HddLib\   … アプリ本体（このPC用。.NET 8 デスクトップ ランタイムが必要）
#   publish\hddscan\  … 他PC用のスキャナ（hddscan.exe 1つだけ。.NET が入っていない PC でも動く）
# 使い方: powershell -ExecutionPolicy Bypass -File tools\publish.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'publish'

Write-Host '== HddLib（アプリ本体）'
dotnet publish (Join-Path $root 'HddLib.App\HddLib.App.csproj') -c Release -r win-x64 --self-contained false `
    -o (Join-Path $out 'HddLib') -nologo
if (-not $?) { throw 'HddLib の発行に失敗しました' }

Write-Host '== hddscan（他PC用・単一ファイル）'
dotnet publish (Join-Path $root 'HddLib.Scan\HddLib.Scan.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -o (Join-Path $out 'hddscan') -nologo
if (-not $?) { throw 'hddscan の発行に失敗しました' }

# 他PCでも同じ除外条件・拡張子でスキャンできるよう、このPCの設定を添える（あれば）
$data = Join-Path $out 'HddLib\Data'
foreach ($f in 'exclude_presets.json', 'extensions.json') {
    $src = Join-Path $root "Data\$f"
    if (Test-Path $src) {
        New-Item -ItemType Directory -Force (Join-Path $out 'hddscan\Data') | Out-Null
        Copy-Item $src (Join-Path $out "hddscan\Data\$f") -Force
    }
}

@'
hddscan の使い方（他の PC で）

1. この hddscan フォルダごと、USB メモリなどで他の PC にコピーします。
2. その PC でコマンドプロンプト（または PowerShell）を開き、このフォルダで実行します。
     hddscan scan D:\                ← ドライブ全体をスキャン
     hddscan scan C:\                ← C: はユーザーフォルダだけ（root-add で追加できます）
     hddscan export                  ← 結果を <PC名>_<日時>.hddlib に書き出す
3. 書き出した .hddlib をメインの PC に持ってきて、HddLib の画面にドラッグ＆ドロップ
   （または メニュー「ファイル → 他の PC のカタログを取り込む」）。

除外フォルダ・管理対象の拡張子は Data\ の json で変えられます（メインの PC と同じものが入っています）。
'@ | Set-Content (Join-Path $out 'hddscan\README.txt') -Encoding UTF8

Get-ChildItem (Join-Path $out 'hddscan') | Select-Object Name, Length | Format-Table -AutoSize
