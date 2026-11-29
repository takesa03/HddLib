# HddLib

外付けHDD・NAS・各PCのデータファイル（フォルダ名・ファイル名）をカタログ化して、どこに何があるかを探せるようにする Windows アプリ。
つないでいないHDDも、最後に調べた時点の内容で検索・閲覧できる。ユーザーのファイルは読むだけで、変更しない。
計画は [PLAN.md](PLAN.md)。現在 Phase 5（他PC対応）まで。

## 主な機能

- **カタログ化**: 管理対象の拡張子（jpg, fits, ser, mp4, cr2, aup, vhdx など）のファイルだけを SQLite に記録。2回目以降は差分だけ反映、フォルダ単位の部分スキャンもできる
- **ボリューム識別**: ルートの隠しファイル `.hddlib_id`（書けない場所はシリアル番号、NAS は UNC パス）で識別。ドライブレターが変わっても同じボリュームとして扱う
- **除外**: Windows・AppData・開発用・NAS 管理領域などのプリセットをボリュームごとに切り替え。「このフォルダを除外」も可
- **調査日の記録**: ボリューム・フォルダ・ファイルごとに最終確認日を残し、180日以上調べていないものは色で警告
- **画面**: エクスプローラー風の3ペイン（PC/NAS → ボリューム → フォルダのツリー、一覧、詳細）、ダークテーマ
- **検索**: 日本語の部分一致（FTS5 trigram）。空白区切りは AND、`or` / `|` で OR。種類・期間・サイズで絞り込み
- **重複とバックアップ**: サイズ → 部分ハッシュ（先頭・中央・末尾 64KB、XxHash128）→ 全体ハッシュで確定。スキャンのあと重複候補の部分ハッシュを自動で計算（設定で切り替え）
  - 調べる範囲をメイン画面で選んでいる場所に絞れる（範囲の中どうしだけ比べることも可）。最小サイズ・場所・確定状態で絞り込み
  - タブ: 「ファイルの重複」「フォルダ別に見る」「フォルダの重複」「バックアップの無いファイル」
  - **フォルダ別に見る**: 範囲のフォルダを左にツリー表示し、フォルダごとに「コピー無し／同じボリューム内だけ／別ボリュームにもあり／未計算」の件数を表示。ファイルを選ぶと、自分を含む同じファイルの置き場所を一覧
- **イメージバックアップ一覧**（表示 → イメージバックアップ…）: `WindowsImageBackup` 内のバックアップを、PC・作成日時・サイズ・置き場所で一覧。アクセス拒否で中を読めなかった PC も表示
- **飛ばしたフォルダ**（表示 → 飛ばしたフォルダ…）: アクセスできずに飛ばしたフォルダの一覧（前回の記録は残す）
- **他PC対応**: ネットワーク越しスキャン（共有一覧の取得、隠し共有の手動追加）。見えないPCは `hddscan.exe` で `.hddlib` に書き出し、メインPCへドラッグ＆ドロップで取り込み
- **その他**: 統計、CSV 出力、DB バックアップ、USB の抜き差し検出、一覧からファイルを開く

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
