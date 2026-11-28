# HddLib

外付けHDD・NAS・各PCのデータファイル（フォルダ名・ファイル名）をカタログ化して、どこに何があるかを探せるようにする Windows アプリ。
計画は [PLAN.md](PLAN.md)。現在 Phase 5（他PC対応）まで。

## 構成

| プロジェクト | 内容 |
|---|---|
| HddLib.App | WPF アプリ（`HddLib.exe`）。左にツリー、右に一覧と詳細 |
| HddLib.Core | ボリューム識別、除外ルール、管理対象の拡張子、フォルダの走査 |
| HddLib.Data | SQLite カタログ（スキーマ、差分書き込み、検索） |
| HddLib.Scan | コマンドライン版（`hddscan.exe`） |
| HddLib.Tests | xUnit |

DB と設定は exe と同じフォルダの `Data\`（`catalog.db`, `exclude_presets.json`, `extensions.json`）。
環境変数 `HDDLIB_DATA` か `--data` で別の場所にできる（App と hddscan で同じ DB を使うときに便利）。

## ビルド・テスト

```powershell
dotnet build HddLib.slnx
dotnet test HddLib.Tests\HddLib.Tests.csproj
```

## hddscan の使い方

```powershell
hddscan scan E:\                      # 登録してスキャン（ドライブ全体 / スキャン対象フォルダすべて）
hddscan scan "E:\Capture\2024"        # そのフォルダだけ調べ直す（部分スキャン）
hddscan scan \\LS-CH15L\Media         # ネットワーク共有（L: のような割り当てドライブでも同じ）
hddscan root-add C:\AstroData         # スキャン対象フォルダを追加（C: の既定はユーザーフォルダ）
hddscan volumes                       # 登録済みボリューム
hddscan search M42 fits               # ファイル名で探す（空白区切りは AND）
hddscan exts E:\                      # 管理対象外の拡張子の集計（追加候補を探す）
hddscan errors                        # 飛ばしたフォルダ
hddscan hash                          # 重複の候補の部分ハッシュを計算（hash full で上位の候補を全体ハッシュで確定）
hddscan dupes / dupes folders         # 重複の一覧（無駄な容量の大きい順）
hddscan unique                        # 他のボリュームに同じものが無いファイルの集計
hddscan export [ファイル]              # カタログを .hddlib に書き出す（他PC → メインPC）
hddscan import <ファイル> [--force]    # .hddlib を取り込む（新しい調査のボリュームだけ置き換え）
hddscan mounts                        # ドライブレターの変化を反映（アプリは起動時と USB の抜き差しで自動）
hddscan backup D:\backup\catalog.db   # DB をコピー
```

## アイコン

`python tools/make_icon.py --preview` で `HddLib.App/AppIcon.ico` と見本 `tools/icon_preview.png` を作り直す（Pillow が必要）。


## 発行（他PCへの配布）

```powershell
powershell -ExecutionPolicy Bypass -File tools\publish.ps1
```

- `publish\HddLib\` … アプリ本体（.NET 8 デスクトップ ランタイムが必要）
- `publish\hddscan\` … 他PC用。`hddscan.exe` 1つ（約36MB、.NET 不要）と README.txt、このPCの除外・拡張子の設定


## ライセンス

MIT License（[LICENSE](LICENSE)）
