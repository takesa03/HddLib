# HddLib 実装計画書（WPF デスクトップアプリ版）

複数の外付けHDD・NAS・各PCに保存されたデータファイルの「フォルダ／ファイル名」をローカルDBにカタログ化し、
**どこに何があるか検索できる** ・ **重複して無駄になっている領域を見つけられる** Windows デスクトップアプリ。

作成日: 2026-11-28（改訂: UI を WPF デスクトップアプリに決定）

---

## 1. 目的と前提

| 項目 | 方針 |
|---|---|
| 対象 | ユーザーデータ（写真・動画・天体撮影データ・ドキュメント等）。OS・アプリ領域は除外 |
| 対象メディア | 内蔵ドライブ、USB外付けHDD（NTFS / exFAT / FAT32）、NAS（SMB共有）、他PC |
| 更新タイミング | ユーザー操作起点のみ。調べたくなったときに、ツリーで選んだドライブやフォルダをその場でさっと再スキャンする。タスクスケジューラ・常駐監視は使わない（変更されるのはごく一部の想定） |
| 他PCの扱い | ①SMB共有で見えるならネットワーク越しにスキャン ②見えないなら各PCで単体スキャナを実行→結果ファイルを持ち寄ってマージ |
| 安全性 | **読み取り専用**。ファイルの削除・移動はアプリからは行わない（重複は「候補提示」とエクスプローラーで開くまで） |
| オフライン検索 | 接続されていないHDDも、最後にスキャンした時点の内容で検索・ブラウズできること（最重要要件） |

### 現在の環境で確認できたこと

- C: OS (NTFS) / D: LEGEND800_2TB (NTFS, 内蔵SSD) / E: CAPTURE1 (**exFAT**, BUFFALO USB外付け 8TB) / L: `\\LS-CH15L\Media`（NAS, SMB）
- .NET SDK 9・10 がインストール済み（既存アプリと同じく **.NET 8 ターゲット**でビルド可能）
- exFAT と SMB があるため、NTFS専用の高速化（MFT直読み・USNジャーナル）だけには頼れない → 汎用列挙を基本にし、NTFS高速化は後から差し替え可能にする

---

## 2. 既存アプリとの共通方針（AstroPhotoChecker / TimelapseChecker / AstroGear に揃える）

| 項目 | 内容 |
|---|---|
| ソリューション | `HddLib.slnx`（App / Core / Data / Scan(CLI) / Tests の分割） |
| ターゲット | App: `net8.0-windows10.0.19041.0`（`TargetPlatformMinVersion` 10.0.17763.0）、ライブラリ: `net8.0` |
| 言語設定 | `LangVersion latest` / `Nullable enable` / `ImplicitUsings enable` |
| MVVM | **CommunityToolkit.Mvvm**（`ObservableObject`, `[ObservableProperty]`, `[RelayCommand]`） |
| DI | Microsoft.Extensions.DependencyInjection（AstroGear と同様。画面・サービスが多くなるため採用） |
| テーマ | 共通ダークテーマのカラーパレット（`BackgroundBrush #1E1E1E` 等）を `App.xaml` に。`DarkTitleBar` で全ウィンドウのタイトルバーを暗色化 |
| バージョン | `VersionMajorMinorBuild`（手動）＋ `revision.txt` を BeforeBuild で自動インクリメント。アイコン更新時に apphost を再生成するターゲットも同梱 |
| 設定保存 | `SettingsStore`（JSON、アプリフォルダの `Data\settings.json`） |
| テスト | xUnit |

---

## 3. 必要な機能

### 3.1 ボリューム（ドライブ）の識別 ★重要
外付けHDDはドライブレターが毎回変わるため、レターではなく**ボリューム固有ID**で管理する。

**ID ファイル方式を第一とし、書けない場合は指紋（フィンガープリント）方式に自動で切り替える。**

1. **ID ファイル `.hddlib_id`**（UUID・登録日時・表示名を書いた数百バイトの JSON。隠し属性を付ける）
   - 置き場所は「**スキャンルートの最上位**」。ローカルドライブならドライブ直下（`E:\.hddlib_id`）、
     ネットワークなら共有のルート（`\\LS-CH15L\Media\.hddlib_id`）や登録したフォルダ（`\\PC2\Share\Photos\.hddlib_id`）
   - 登録時に書き込みを試し、成功したらその UUID を `volumes.uid` にする
   - スキャン開始時に読み、UUID が一致するボリュームとして扱う（ドライブレター・接続PCが変わっても同一）
2. **書き込みできない場合のフォールバック**（読み取り専用メディア、権限なし、NAS の共有ルートに書けない等）
   - ローカル: ボリュームシリアル（`GetVolumeInformationW`）＋ ラベル ＋ 容量 ＋ ファイルシステム の組み合わせ
   - ネットワーク: 正規化した UNC パス（`\\ホスト名\共有名\サブパス`、大文字小文字無視）＋ 共有のボリュームシリアル（UNC ルートにも `GetVolumeInformationW` が使える）
   - どちらの方式で識別しているかをボリューム画面に表示し、後から書き込めるようになったら ID ファイル方式へ移行できる
3. 補助情報: 物理ディスクのモデル・シリアル（WMI `Win32_DiskDrive`。USB外付けは取れないことがある）
4. 注意するケース:
   - **割り当てたネットワークドライブ（L: など）は UNC に変換**して扱う（`WNetGetConnection`）。`L:\` と `\\LS-CH15L\Media` を同じものと認識する
   - ドライブを丸ごとクローンすると ID ファイルもコピーされ同じ UUID が2台に存在する → シリアルや容量が登録時と違えば「別のドライブの可能性」と警告し、新しい UUID の発行を選べるようにする
   - ID ファイル自体はスキャン対象から除外
- ユーザーが付ける **表示名**（例:「天体撮影 8TB #1」）と **保管場所メモ**（例:「押入れ 箱A」）
- 接続中のボリュームは自動検出してオンライン表示（`DriveInfo.GetDrives()` ＋ USB 抜き差しで `WM_DEVICECHANGE` を受けて更新）

### 3.2 スキャン（ファイル一覧の取得）
- 記録項目: 相対パス・名前・拡張子・サイズ・更新日時・作成日時・属性
- 方式: .NET の **`FileSystemEnumerable<T>`**（`System.IO.Enumeration`）
  - FindFirstFileEx の結果をそのまま変換するので、ファイルごとの追加 stat が不要で高速
  - 長いパス（260文字超）は .NET 8 では標準対応
  - フォルダ単位で並列化（USB HDD は並列にしても速くならないため、ボリューム種別で並列度を変える：SSD/NAS は 4、HDD は 1〜2）
- 除外ルールは**あらかじめ定義済みのプリセット**として持ち、スキャン前に自動適用する（詳細は 3.2.1）
- **スキャン対象フォルダ（スキャンルート）を1ボリュームに複数登録できる**
  - 外付けHDD・データドライブは既定で「ドライブ全体」
  - C: のようなシステムドライブは既定でユーザーフォルダ（`C:\Users\<名前>` 配下）に加え、任意のフォルダ（例: `C:\AstroData`, `C:\Work`）を追加できる
  - フォルダ選択ダイアログで追加・削除し、ルートごとに有効/無効を切り替えられる
- **アクセスできないフォルダはスキップ**してスキャンを続ける。スキップしたパスと理由（アクセス拒否・パスが長すぎる・I/Oエラー等）は直近のスキャン結果として表示する（次のスキャンで上書き）
- 落とし穴への対処:
  - **ジャンクション／シンボリックリンク（ReparsePoint）は辿らない**（無限ループ・二重計上防止）
  - **OneDrive等のクラウドプレースホルダ**（`RecallOnDataAccess` / `Offline` 属性）は中身を読まない（読むとダウンロードが走る）
  - アクセス拒否フォルダはエラーログに残してスキップ、スキャンは継続
  - 更新日時の分解能差（NTFS 100ns / exFAT 10ms / FAT 2秒 / SMB）→ 比較は2秒の許容差
- 進捗表示（件数・容量・経過時間・現在のフォルダ）と**キャンセル**（`CancellationToken` / `IProgress<T>`）
- 将来の高速化オプション（Phase 6）: NTFS ボリュームは `FSCTL_ENUM_USN_DATA` による MFT 列挙（管理者権限要）で数百万件を数秒、USN ジャーナルで差分のみ取得

### 3.2.1 除外フォルダの事前定義
スキャンのたびに指定しなくて済むよう、除外ルールを**名前付きプリセット**として定義しておき、ボリュームごとにどれを使うかを選ぶ。

**組み込みプリセット**（初回起動時に作成。ON/OFF・編集可能）:

| プリセット | 主な内容 | 既定 |
|---|---|---|
| Windows システム | `\Windows`, `\Program Files*`, `\ProgramData`, `\$Recycle.Bin`, `\System Volume Information`, `\$WinREAgent`, `\Recovery`, `\PerfLogs`, `\MSOCache`, `pagefile.sys`, `hiberfil.sys`, `swapfile.sys`, `DumpStack.log*` | ON |
| ユーザーのアプリ領域 | `\Users\*\AppData`, `\Users\Default`, `\Users\Public\Libraries`, `NTUSER.DAT*` | ON |
| OS の付帯ファイル | `Thumbs.db`, `desktop.ini`, `.DS_Store`, `~$*`（Office 一時ファイル）, `*.tmp` | ON |
| 開発用の生成物 | `.git`, `.vs`, `node_modules`, `__pycache__`, `.venv`, `bin`, `obj`, `packages` | ON |
| クラウド同期の管理領域 | `.dropbox.cache`, `.sync`, OneDrive のプレースホルダ（属性で判定） | ON |
| NAS の管理領域 | `@Recycle`, `#recycle`, `@eaDir`, `.AppleDouble`, `trashbox`（LinkStation のごみ箱） | ON |
| ゲーム・アプリのライブラリ | `SteamLibrary`, `Epic Games`, `XboxGames`, `WindowsApps` | ON |

**ルールの書き方**（1行1ルール）:
- `\Windows` のように `\` で始まる → **ボリュームのルートから**のパスに一致
- `node_modules` のように名前だけ → **どの階層でも**その名前のフォルダに一致
- ワイルドカード `*` `?` に対応（`Program Files*`, `~$*`）。上級者向けに `re:` を付けると正規表現
- フォルダ用とファイル用を区別（末尾に `\` があればフォルダのみ）
- 属性による除外: 隠し・システム属性、クラウドのみのファイル、指定サイズ未満（それぞれチェックボックス）
- `!` で始まる行は**例外（除外しない）**。例: `!\Users\*\AppData\Roaming\Stellarium`（AppData 内でも残したいデータ）

**適用範囲**:
- 共通（全ボリューム）で有効にするプリセット ＋ **ボリュームごとの追加ルール／プリセットの ON/OFF**
  - 例: 撮影データ用 HDD ではシステム系プリセットを OFF にして高速化、C: では全部 ON
- ボリューム画面のフォルダツリーで、右クリック「このフォルダを除外」で追加することもできる

**確認と保存**:
- 設定画面に「**プレビュー**」ボタン: 選んだボリュームの直近スキャン結果に今のルールを当てると、何件・何GB除外されるかを表示
- ルールを変えた後の再スキャンで、新たに除外対象になったレコードは削除扱いにする（再スキャンせずに今すぐ反映するボタンも用意）
- プリセットは アプリフォルダの `Data\exclude_presets.json` に保存し、**エクスポート／インポート**できる（`hddscan.exe` にも同じファイルを渡せるので、他PCでも同じ除外条件でスキャンできる）
- 組み込みプリセットの既定値は Core に埋め込みリソースとして持ち、「既定に戻す」が可能（AstroPhotoChecker の header_map と同じ方式）

### 3.2.2 管理対象の拡張子
**記録するファイルは拡張子で決める**（ホワイトリスト方式）。OS・アプリの細かいファイルが自然に除外され、DB が小さく、スキャンと重複検出が速くなる。

- 管理対象の拡張子は**カテゴリごと**に定義し、設定画面で追加・削除・ON/OFF できる（大文字小文字は区別しない）
- 初期値（ユーザー指定の拡張子）:

| カテゴリ | 拡張子 |
|---|---|
| 写真・画像 | jpg, tif, cr2, pspimage |
| 天体撮影 | fits, ser |
| 動画 | mp4, mpg, avi |
| 音声 | m4a |
| 文書 | txt, md, pdf |
| 3D モデル | stl |
| 動画編集プロジェクト | aup（AviUtl）, vsp |
| 仮想ディスク | vhd, vhdx |

- 追加候補として提示するもの（初期は OFF。設定画面でチェックするだけで有効化）:
  jpeg, png, cr3, nef, arw, dng, heic / fit, fts, xisf / mov, mts, m2ts, mkv / wav, mp3, flac / exo（AviUtl のオブジェクト） / docx, xlsx, pptx / 3mf, obj, step など
- **未登録の拡張子の集計**: スキャン時に管理対象外の拡張子も「拡張子・件数・合計サイズ」だけはボリュームごとに集計して保存する（ファイル単位では記録しない）。
  設定画面で「件数・容量の多い未登録拡張子」を一覧表示し、ワンクリックで管理対象に追加できる → 種類が多くても漏れに気づける
- 拡張子を追加した場合、そのファイルは**次回スキャンで取り込まれる**（追加した拡張子の存在するボリュームを、集計結果から一覧表示して再スキャンを促す）
- 拡張子を外した場合は、既存レコードをすぐ非表示にする（再スキャン不要）
- 除外フォルダ（3.2.1）は拡張子より先に適用する（除外フォルダの中は列挙しないので速い）
- 補足: AviUtl の編集データ（`.aup`）は素材の動画・画像を絶対パスで参照するだけで、素材本体は含まない。
  素材を別ドライブへ移すと開けなくなるため、将来の拡張（Phase 6）として「`.aup` が参照している素材ファイルがカタログ上のどこにあるか／見つからないか」を調べる機能を候補にする

### 3.3 差分更新（増分スキャン）
**DB は常に「最新の状態」だけを持つ。変更履歴・削除履歴は持たない。**
- 再スキャン時は「パス＋サイズ＋更新日時」が同じなら**既存レコードを維持**（ハッシュ再計算なし）
- 無くなったファイル・フォルダはその場で DB から削除する
- スキャン完了時に「追加 N / 変更 N / 削除 N / スキップ N」の件数だけ表示する（記録はしない）
- **部分スキャン**: ツリーで選んだフォルダ配下だけを再スキャンできる（変化はごく一部の想定なので、ドライブ全体を回さずに済む）。そのフォルダ配下だけを差し替える
- 実装: 列挙結果を一時テーブルへバルク INSERT → SQL で既存と突き合わせ（数百万件でも高速）

### 3.3.1 調査日（スキャン日時）の記録
「いつ時点の情報か」が分かるよう、調査日をすべての階層で記録・表示する。

| 対象 | 記録する日時 | 表示する場所 |
|---|---|---|
| ボリューム | 最終調査日（最後に完了したスキャンの日時）、初回登録日 | ツリー（ツールチップ）、ボリューム情報、検索結果 |
| スキャンルート | ルートごとの最終調査日（ルートだけ追加でスキャンした場合も区別） | ボリューム編集画面 |
| フォルダ | 最終調査日（部分スキャンするとその配下だけ更新される） | ツリー・一覧 |
| ファイル | **初回確認日**（最初に見つけた調査日）・**最終確認日**（最後に存在を確認した調査日） | 一覧・検索結果 |
| ハッシュ | 計算日時（`hashed_at`） | 重複画面 |
| インポート | 元のスキャン日時（取り込んだ日時ではなく、他PCで調査した日時を最終調査日にする） | ボリューム情報 |

- 検索結果に「最終確認日」列を出し、**調査日で絞り込み・並べ替え**できる（例:「1年以上調査していないドライブ上のファイル」）
- 最終調査日が古いボリュームは色で警告（既定: 180日以上。設定で変更可）
- 日時は UTC で保存し、表示は日本時間（AstroPhotoChecker の `Jst` と同じ扱い）
- スキーマ: `files` に `first_seen_at`, `last_seen_at`、`volumes` に `registered_at`, `last_scanned_at`、`scan_roots` と `dirs` に `last_scanned_at` を持たせる（scan_id 経由でも引けるが、検索・表示を速くするため日時を直接持つ）

### 3.4 重複検出 ★主要目的
TB級のデータを全部ハッシュすると数時間〜数日かかるため、**段階的に絞り込む**:

1. **サイズ一致**でグルーピング（DBクエリのみ・即時）
2. 同サイズ群だけ**部分ハッシュ**（先頭64KB＋中央64KB＋末尾64KB を XxHash128）
3. 部分ハッシュも一致した群だけ**全体ハッシュ**（ユーザーが「確定」を押したとき／オンラインのボリュームのみ）
- ハッシュは `System.IO.Hashing` の **XxHash128**（Microsoft 製、非常に高速）
- 対象は管理対象の拡張子のファイルのみ（3.2.2）。最低サイズは設けない（0バイトのファイルだけは除外）
- 拡張子が違っても中身が同じファイル（`.jpg` と `.JPG`、`.fits` と `.fit` など）も同一とみなす（比較はサイズとハッシュのみ）
- vhd/vhdx のような巨大ファイルは全体ハッシュに時間がかかるため、全体ハッシュの前に推定時間を表示する
- 計算済みハッシュは「サイズ＋更新日時」が変わらない限り再利用。オフラインのドライブは計算済みハッシュで比較

**フォルダ単位の重複**（バックアップを丸ごと二重に取っている典型ケース）:
- 各フォルダに「配下ファイルの (相対パス, サイズ[, ハッシュ]) から作る署名」を持たせ、同一署名フォルダを検出
- 「フォルダAの内容はフォルダBに完全に含まれる」（部分集合）判定 → 片方を消してよいかの判断材料

レポート:
- 重複グループごとの所在一覧と**無駄容量（サイズ×(コピー数−1)）**、無駄容量の大きい順
- 「同一ドライブ内の重複（純粋な無駄）」と「別ドライブ間の重複（バックアップとして意味がある可能性）」を区別
- 逆に「**1箇所にしか存在しないファイル**（バックアップ無し）」の一覧

### 3.5 検索・閲覧
- ファイル名・フォルダ名の部分一致検索（日本語対応）
  - SQLite **FTS5 の trigram トークナイザ**で部分一致を高速化（3文字以上）。1〜2文字は LIKE にフォールバック
  - 入力しながら検索（デバウンス 300ms）、結果はページングして DataGrid の仮想化で表示
- 絞り込み: 種類（画像・動画・RAW・FITS・文書・音声…、拡張子グループは設定で編集）、サイズ範囲、更新日範囲、ボリューム、オンラインのみ
- 結果に「どのドライブ（表示名・保管場所・接続状態）の、どのパス」かを表示
- 右クリック: エクスプローラーで開く（接続中のみ）／パスをコピー／同じファイルの他のコピーを表示
- フォルダツリー（オフラインのドライブもブラウズ可能。TreeView は遅延読み込み）
- 統計: ボリューム別使用量、種類別容量、大きいフォルダランキング、最終スキャンが古いドライブの警告
- CSV エクスポート

### 3.6 他PC・ネットワーク対応
想定: Windows PC 約5台＋NAS（LinkStation `\\LS-CH15L`）、ネットワーク共有あり。**ネットワーク越しスキャンが基本、単体スキャナは補助**。

- **ネットワーク越しスキャン**: UNCパス（`\\PC名\共有名`）をスキャンルートとして登録。NAS（L:）も同じ扱い
  - 「ホスト」画面で PC 名を登録すると、そのPCの共有一覧（`NetShareEnum`）を表示し、チェックして登録できる
  - 管理共有（`\\PC\D$`）は管理者資格情報が必要なため、データフォルダを明示的に共有する運用を推奨
  - 資格情報はアプリでは保存しない。Windows の資格情報マネージャー（エクスプローラーで一度接続して「資格情報を記憶する」）に任せる
  - 接続できない共有はスキャン前の疎通チェックで「オフライン」と表示し、スキップする
  - 複数の共有をまとめて順番にスキャンする「一括スキャン」（PC・NAS ごとに並列、同じ機器の中は順番）
- **単体スキャナ `hddscan.exe`**（HddLib.Scan、CLI）:
  - **自己完結型・単一ファイル発行**（`PublishSingleFile` + `SelfContained`）で、.NET 未導入のPCでもコピーして実行するだけ
  - そのPCのボリュームをスキャンして **`<ホスト名>_<日時>.hddlib`（中身はSQLite）** を出力
  - USBメモリや共有フォルダ経由でメインPCへ持ってきて、アプリにドラッグ＆ドロップで**インポート** → ボリュームIDをキーにマージ
  - 古いエクスポートを後から取り込んでも新しいデータを上書きしないよう、スキャン日時で判定
- 同じUSB HDDを別PCに挿してスキャンしても、ボリュームIDで同一ドライブとして扱う
- Core のスキャン処理は App と Scan で共通（同じコードを使う）

### 3.7 （任意）メタデータ拡張
- FITS ヘッダ（`OBJECT`, `DATE-OBS`, `EXPTIME`, `FILTER`）→「M42 のライトフレームはどこ？」が検索可能に（AstroPhotoChecker の header_map の考え方を流用できる）
- 写真 EXIF（撮影日・機種）、動画の長さ・解像度
- いずれも重いので「対象拡張子のみ・ユーザー指示時のみ」取得

---

## 4. 技術選定

| 層 | 選定 | 理由 |
|---|---|---|
| UI | WPF + CommunityToolkit.Mvvm + DI | 既存アプリと統一 |
| DB | **SQLite**（WAL、FTS5 trigram）を **Microsoft.Data.Sqlite + SQLitePCLRaw.bundle_e_sqlite3** で | サーバ不要・1ファイル。同梱SQLiteは trigram（3.34+）対応 |
| DBアクセス | **生SQL（＋必要なら Dapper）**。EF Core は使わない | 数百万行のバルク投入・差分SQLが主体で、EF Core の変更追跡は遅すぎる |
| 列挙 | `FileSystemEnumerable<T>` | 追加 stat 不要で高速、長いパス対応 |
| ボリューム情報 | P/Invoke（`GetVolumeInformationW` 等）、WMI（`System.Management`） | |
| ハッシュ | `System.IO.Hashing`（XxHash128） | 暗号強度不要・最速クラス |
| グラフ（統計画面） | LiveChartsCore.SkiaSharpView.WPF | AstroPhotoChecker と同じ |
| 配布 | App: フレームワーク依存発行 / hddscan: 自己完結単一ファイル | |

**DB の置き場所: アプリフォルダ内のサブフォルダ `Data\`**（`HddLib.exe` と同じ場所に `Data\catalog.db`、設定ファイルも同じフォルダ）。
アプリフォルダごとコピーすれば別PCに持っていける。インストール先は書き込み可能なフォルダ（`Program Files` 以外、例: `D:\Tools\HddLib`）とする。
NAS 上で DB を直接開くのは SQLite のロック仕様上危険なので非推奨。

**バックアップ: 任意のタイミングでファイルコピー**。メニュー「DB をバックアップ」→ 保存先を選ぶと `catalog_yyyyMMdd_HHmm.db` としてコピーする
（使用中でも壊れないよう SQLite の Online Backup API を使う）。自動バックアップ・世代管理はしない。復元は DB ファイルを置き換えるだけ。

---

## 5. データモデル（SQLite スキーマ案）

```sql
CREATE TABLE hosts (
  id INTEGER PRIMARY KEY, name TEXT UNIQUE, note TEXT
);

CREATE TABLE volumes (
  id INTEGER PRIMARY KEY,
  uid TEXT UNIQUE,            -- シリアル+ラベル+容量 / .hddlib_id のUUID / \\host\share
  label TEXT, fs_type TEXT, total_bytes INTEGER, free_bytes INTEGER,
  serial TEXT, disk_model TEXT, media_kind TEXT,   -- 'ssd' | 'hdd' | 'usb' | 'network'
  display_name TEXT, location_note TEXT,
  host_id INTEGER REFERENCES hosts(id),
  registered_at TEXT, last_scanned_at TEXT, last_scan_source TEXT  -- 'local' | 'network' | 'import'
);

-- volumes.uid の識別方式: id_method TEXT  -- 'idfile' | 'fingerprint' | 'unc'

CREATE TABLE scan_roots (     -- ボリューム内のスキャン対象フォルダ（複数可）
  id INTEGER PRIMARY KEY, volume_id INTEGER REFERENCES volumes(id), rel_path TEXT, enabled INTEGER, last_scanned_at TEXT
);

CREATE TABLE ext_stats (      -- 管理対象外の拡張子の集計（スキャンごとに上書き）
  volume_id INTEGER, ext TEXT, file_count INTEGER, total_size INTEGER,
  PRIMARY KEY(volume_id, ext)
);

CREATE TABLE scan_errors (   -- 直近のスキャンでスキップしたパス（ボリュームごとに次のスキャンで上書き）
  volume_id INTEGER, path TEXT, message TEXT
);

CREATE TABLE dirs (
  id INTEGER PRIMARY KEY, volume_id INTEGER, parent_id INTEGER, name TEXT,
  rel_path TEXT,
  total_size INTEGER, file_count INTEGER,   -- 配下集計（スキャン後に再計算）
  signature BLOB,                           -- フォルダ重複検出用
  last_scanned_at TEXT,
  UNIQUE(volume_id, rel_path)
);

CREATE TABLE files (
  id INTEGER PRIMARY KEY, dir_id INTEGER REFERENCES dirs(id),
  name TEXT, ext TEXT, size INTEGER, mtime INTEGER, ctime INTEGER, attrs INTEGER,
  quick_hash BLOB, full_hash BLOB, hashed_at TEXT,
  first_seen_at TEXT, last_seen_at TEXT,
  UNIQUE(dir_id, name)
);
CREATE INDEX idx_files_size ON files(size);
CREATE INDEX idx_files_ext  ON files(ext);
CREATE INDEX idx_files_hash ON files(full_hash);

CREATE VIRTUAL TABLE name_fts USING fts5(name, content='files', content_rowid='id', tokenize='trigram');
CREATE VIRTUAL TABLE dir_fts  USING fts5(name, content='dirs',  content_rowid='id', tokenize='trigram');

CREATE TABLE schema_version (version INTEGER);   -- マイグレーション管理
```

規模感: 1ファイルあたり約150〜250バイト → **100万ファイルで200MB前後**。

---

## 6. 画面構成

**エクスプローラーと同じ 3 ペイン構成**を基本にし、全体像をツリーで把握できるようにする。

```
┌─────────────────────────────────────────────────────────────────────┐
│ [検索ボックス ________________] [種類▼][期間▼]  [スキャン] [重複] [設定] │  ← ツールバー
├──────────────────────┬──────────────────────────────────────────────┤
│ ▼ 🖥 MAIN-PC           │  名前            サイズ   更新日     最終確認日 │
│   ▼ 💽 D: LEGEND800    │  M42_001.fits   32 MB   2026/10/01  2026/11/28 │
│      ▶ Astro  120 GB  │  M42_002.fits   32 MB   2026/10/01  2026/11/28 │
│      ▶ Video   80 GB  │  ...                                          │
│ ▼ 🗄 NAS LS-CH15L      │                                               │
│   ▶ Media     1.2 TB  │                                               │
│ ▼ 🔌 外付けHDD          ├──────────────────────────────────────────────┤
│   ▶ 天体撮影8TB#1 ●接続 │  詳細: フルパス・保管場所・調査日・同じファイルの他のコピー │
│   ▶ 予備2TB  ○未接続   │                                               │
│ ▶ 🖥 PC2 / PC3 ...     │                                               │
├──────────────────────┴──────────────────────────────────────────────┤
│ ステータスバー: 選択中の合計 / スキャン進捗 [キャンセル] / DB 件数           │
└─────────────────────────────────────────────────────────────────────┘
```

**左: ツリー（全体像）**
- 階層: **PC・NAS → ボリューム（ドライブ・共有）→ フォルダ**。外付けHDDはどのPCにも属さない「外付けHDD」グループにまとめる（つなぐPCが変わるため）
- 各ノードに**合計サイズ・対象ファイル数**を表示（スキャン時に集計済みなので即表示）。サイズ順／名前順の切り替え
- 接続状態をアイコンで表示（●接続中 ／ ○未接続）。未接続でも中身を最後の調査時点で閲覧できる
- 最終調査日が古いノードは色を変える（ツールチップで調査日を表示）
- 遅延読み込み（開いたときに子フォルダを DB から読む）で数百万件でも軽快に動かす
- 右クリック: **このフォルダを再スキャン**（部分スキャン）／ドライブ全体をスキャン／エクスプローラーで開く／このフォルダを除外／ボリュームの編集（表示名・保管場所・スキャン対象フォルダ）／パスをコピー
- 未登録の接続中ドライブ・共有は「新規」として表示し、右クリックで登録

**右上: 一覧**
- ツリーで選んだフォルダの中身（サブフォルダ＋ファイル）を表示。列: 名前・サイズ・種類・更新日・最終確認日。列クリックで並べ替え
- 「サブフォルダも含めて表示」に切り替えると、配下の全ファイルを平らに一覧
- 検索ボックスに入力すると、一覧が**検索結果**に切り替わる（ツリーで選んだ範囲内で検索／全体で検索を切り替え）。結果の行をダブルクリックするとツリーがその場所へ移動
- DataGrid の仮想化で大量件数でも軽快に

**右下: 詳細**
- 選んだファイルのフルパス、ボリュームの表示名・保管場所・接続状態、調査日、ハッシュ、**同じファイルの他のコピーの場所**

**別ウィンドウ**
| 画面 | 内容 |
|---|---|
| **重複** | ファイル重複グループ（無駄容量順）／フォルダ重複・包含関係／バックアップ無しファイル の3タブ。行を選ぶとメイン画面のツリーがその場所へ移動 |
| **統計** | ボリューム別使用量、種類別容量（グラフ）、大きいフォルダ Top N |
| **ホスト登録** | PC名を入力 → 共有一覧を取得してチェックで登録、疎通確認 |
| **設定** | 除外プリセットの編集（一覧・ON/OFF・ルール編集・プレビュー・既定に戻す・入出力）、管理対象の拡張子（カテゴリ別・追加候補・未登録拡張子の集計からの追加）、並列度、DB バックアップ |
| **インポート** | `.hddlib` ファイルをメイン画面にドラッグ＆ドロップ → 取り込み内容のプレビュー → 実行 |

---

## 7. ソリューション構成

```
HddLib/
├─ PLAN.md / README.md
├─ HddLib.slnx
├─ HddLib.App/                 WPF (net8.0-windows10.0.19041.0, WinExe)
│  ├─ App.xaml                 ダークテーマのパレット・スタイル
│  ├─ MainWindow.xaml / MainViewModel.cs
│  ├─ Views/                   CatalogTree, ItemList, DetailPane, DuplicatesWindow, StatsWindow, HostWindow, SettingsWindow, ImportWindow
│  ├─ ViewModels/
│  ├─ Services/                SettingsStore, DriveWatcher(WM_DEVICECHANGE), ExplorerLauncher
│  ├─ Converters.cs / DarkTitleBar.cs
│  └─ AppIcon.ico / revision.txt
├─ HddLib.Core/                (net8.0) ドメイン・処理ロジック
│  ├─ Volumes/                 VolumeIdentifier（P/Invoke, WMI）
│  ├─ Scanning/                IScanner, FileSystemScanner, ExcludeRules, ScanProgress
│  ├─ Hashing/                 QuickHasher, FullHasher
│  ├─ Duplicates/              FileDuplicateFinder, FolderSignature, ContainmentAnalyzer
│  └─ Models/
├─ HddLib.Data/                (net8.0) SQLite アクセス
│  ├─ Schema/                  schema.sql（埋め込みリソース）, Migrator
│  ├─ CatalogDb.cs             接続・WAL・PRAGMA 設定
│  ├─ ScanWriter.cs            ステージング投入・差分適用
│  ├─ SearchRepository.cs / DuplicateRepository.cs / StatsRepository.cs
│  └─ Exchange/                Exporter, Importer（.hddlib）
├─ HddLib.Scan/                (net8.0, Exe, AssemblyName=hddscan) 他PC用 CLI（自己完結単一ファイル発行）
├─ HddLib.Tests/               xUnit
└─ tools/
   ├─ make_fixture.ps1         テスト用ダミーツリー生成（重複・日本語名・長いパス・ジャンクション）
   └─ publish.ps1              App と hddscan の発行
```

---

## 8. 実装フェーズ

| Phase | 内容 | 完了条件 |
|---|---|---|
| **1. 基盤** | ソリューション雛形（既存アプリと同じ csproj 設定・テーマ・バージョン採番）、スキーマとマイグレーション、ボリューム識別、FileSystemScanner＋除外プリセット（組み込み定義・ルール解釈・例外ルール）＋管理対象拡張子・未登録拡張子の集計、複数スキャンルート、スキャン結果のDB保存、アイコン作成、`hddscan` CLI の最小版（スキャン→DB） | D:・E:・L: をスキャンして対象拡張子の件数が実際と一致。E: のドライブレターを変えても、L: と `\\LS-CH15L\Media` のどちらから見ても同一ボリュームと認識。ID ファイルを書けない場所ではフォールバックで識別 |
| **2. 差分更新** | ステージング→差分適用（最新状態のみ保持）、フォルダ単位の部分スキャン、スキップしたパスの表示、キャンセル | テスト用フォルダで追加/変更/削除件数が正しく、部分スキャンで他のフォルダが変わらない |
| **3. メイン画面（3ペイン）** | ツリー（PC/NAS→ボリューム→フォルダ、サイズ表示、接続状態、右クリックでスキャン）、一覧、詳細、検索（FTS5・絞り込み）、ボリューム登録・編集、スキャン進捗、接続状態の自動検出、DB バックアップ | アプリ上でツリーから全体を見渡し、スキャン→検索→エクスプローラーで開く、が完結 |
| **4. 重複検出** | サイズ→部分ハッシュ→全体ハッシュ、フォルダ署名・包含判定、無駄容量レポート、バックアップ無し一覧、重複画面 | 意図的に作った重複セットを正しく検出し、無駄容量合計が一致 |
| **5. 他PC対応・閲覧系** | エクスポート/インポート（.hddlib）、UNCルート登録、hddscan の単一ファイル発行、ホスト登録画面、統計画面、CSV出力 | 別PCで作った .hddlib を取り込み、全体検索に出る |
| **6. 拡張（任意）** | FITS/EXIF メタデータ、NTFS MFT／USN 高速スキャナ、`.aup` の参照素材チェック | 必要に応じて |

Phase 1〜3 で「検索できる実用最小版」、Phase 4 で重複整理、Phase 5 で全PC統合。

---

## 9. テスト方針

- `tools/make_fixture.ps1` で小さなダミーツリーを生成（重複・リネーム・削除・長いパス・日本語名・ジャンクション・0バイト）
- 単体テスト（xUnit）: 除外ルール、差分判定、ハッシュ段階絞り込み、フォルダ署名・包含判定、インポートのマージ規則、FTS 検索（日本語の部分一致）
- 実機確認: D:（NTFS）・E:（exFAT, USB）・L:（SMB NAS）でスキャン時間と件数を計測

---

## 10. 決定事項（2026-11-28）

1. **ID ファイル**: 書き込みを許可。置き場所はスキャンルートの最上位（ネットワークは共有ルートや登録フォルダ）。書けない場合は指紋方式に自動フォールバック（3.1）
2. **スキャン対象**: 1ボリュームに複数のスキャンルートを登録可能。C: もユーザーフォルダ以外を追加できる。アクセス不可のフォルダはスキップして記録（3.2）
3. **他PC**: Windows 約5台＋NAS、ネットワーク共有あり → ネットワーク越しスキャンが基本（3.6）
4. **管理対象は拡張子で決める**（ホワイトリスト、カテゴリ別、未登録拡張子の集計から追加）。重複検出の最低サイズは設けない（3.2.2, 3.4）
5. **アプリ名 HddLib**。アイコンは下記の試作で確定（ `tools/make_icon.py` → `HddLib.App/AppIcon.ico`, 見本 `tools/icon_preview.png`）
6. **調査日を記録**: スキャン・ボリューム・スキャンルート・フォルダ・ファイル（初回確認日・最終確認日）の各階層で記録し、検索の絞り込みにも使う（3.3.1）
7. **画面**: エクスプローラーのように左にツリー（PC/NAS → ボリューム → フォルダ）、右に一覧と詳細（6章）
8. **更新**: タスクスケジューラは使わない。調べたいときにツリーからドライブ／フォルダ単位でさっとスキャン（3.3）
9. **DB**: アプリフォルダの `Data\` サブフォルダに配置。バックアップは任意のタイミングでファイルコピー。変更・削除の履歴は持たず最新状態のみ（4章, 3.3）

## 11. アイコン

- 既存アプリ（AstroPhotoChecker / hdmi_capture_cs）と同じ構図: 角丸の背景、光る線で描いたモニター、後ろにずらした枠
- 画面の中に**円柱状の HDD**（ディスクを積み重ねたシリンダー。データベースの記号にも見える形）を置く
- 色は**緑系**（背景は深い緑〜黒、線はミントグリーンで発光）
- AstroPhotoChecker の `tools/make_icon.py` と同じく Python + Pillow で 1024px で描いて縮小し、16〜256px の `AppIcon.ico` を生成。`--preview` で各サイズの見本も作る
