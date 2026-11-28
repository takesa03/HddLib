-- HddLib カタログ DB（スキーマ版 1）
-- 日時は UTC の ISO 8601 文字列（yyyy-MM-ddTHH:mm:ssZ）、ファイルの更新・作成日時は UTC の FILETIME（100ns 単位）

CREATE TABLE IF NOT EXISTS meta (
  key   TEXT PRIMARY KEY,
  value TEXT
);

-- PC・NAS
CREATE TABLE IF NOT EXISTS hosts (
  id    INTEGER PRIMARY KEY,
  name  TEXT NOT NULL UNIQUE COLLATE NOCASE,
  kind  TEXT NOT NULL DEFAULT 'pc',         -- 'pc' | 'nas'
  note  TEXT
);

-- ボリューム（内蔵・外付けドライブ、ネットワーク共有）
CREATE TABLE IF NOT EXISTS volumes (
  id               INTEGER PRIMARY KEY,
  uid              TEXT NOT NULL UNIQUE,    -- id:<uuid> | fp:<serial>:<fs>:<size> | unc:\\host\share
  id_method        TEXT NOT NULL,           -- 'idfile' | 'fingerprint' | 'unc'
  label            TEXT,
  fs_type          TEXT,
  serial           INTEGER,
  total_bytes      INTEGER,
  free_bytes       INTEGER,
  media_kind       TEXT NOT NULL,           -- 'fixed' | 'external' | 'network' | 'unknown'
  disk_model       TEXT,
  display_name     TEXT NOT NULL,
  location_note    TEXT,
  host_id          INTEGER REFERENCES hosts(id) ON DELETE SET NULL,
  last_mount       TEXT,                    -- 最後に見つけたルート（E:\ や \\host\share\）
  registered_at    TEXT NOT NULL,
  last_scanned_at  TEXT,
  last_scan_source TEXT,                    -- 'local' | 'network' | 'import'
  disabled_presets TEXT,                    -- このボリュームで無効にする除外プリセット名（改行区切り）
  extra_rules      TEXT                     -- このボリュームだけの追加除外ルール（改行区切り）
);

-- ボリューム内のスキャン対象フォルダ（複数可。'' はボリューム全体）
CREATE TABLE IF NOT EXISTS scan_roots (
  id              INTEGER PRIMARY KEY,
  volume_id       INTEGER NOT NULL REFERENCES volumes(id) ON DELETE CASCADE,
  rel_path        TEXT NOT NULL COLLATE NOCASE,
  enabled         INTEGER NOT NULL DEFAULT 1,
  last_scanned_at TEXT,
  UNIQUE(volume_id, rel_path)
);

-- 管理対象外の拡張子の集計（ボリューム全体のスキャンごとに置き換え）
CREATE TABLE IF NOT EXISTS ext_stats (
  volume_id  INTEGER NOT NULL REFERENCES volumes(id) ON DELETE CASCADE,
  ext        TEXT NOT NULL,
  file_count INTEGER NOT NULL,
  total_size INTEGER NOT NULL,
  PRIMARY KEY(volume_id, ext)
);

-- 直近のスキャンで飛ばしたフォルダ（次のスキャンで置き換え）
CREATE TABLE IF NOT EXISTS scan_errors (
  volume_id INTEGER NOT NULL REFERENCES volumes(id) ON DELETE CASCADE,
  rel_path  TEXT NOT NULL,
  message   TEXT NOT NULL,
  at        TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_scan_errors_volume ON scan_errors(volume_id);

-- フォルダ
CREATE TABLE IF NOT EXISTS dirs (
  id              INTEGER PRIMARY KEY,
  volume_id       INTEGER NOT NULL REFERENCES volumes(id) ON DELETE CASCADE,
  parent_id       INTEGER REFERENCES dirs(id) ON DELETE CASCADE,
  name            TEXT NOT NULL,
  rel_path        TEXT NOT NULL COLLATE NOCASE,  -- ボリュームのルートから（ルート自身は ''）
  total_size      INTEGER NOT NULL DEFAULT 0,   -- 配下すべての管理対象ファイルの合計
  file_count      INTEGER NOT NULL DEFAULT 0,
  signature       BLOB,                     -- フォルダ重複検出用（Phase 4）
  last_scanned_at TEXT,
  UNIQUE(volume_id, rel_path)
);
CREATE INDEX IF NOT EXISTS idx_dirs_parent ON dirs(parent_id);

-- ファイル（管理対象の拡張子のみ）
CREATE TABLE IF NOT EXISTS files (
  id            INTEGER PRIMARY KEY,
  dir_id        INTEGER NOT NULL REFERENCES dirs(id) ON DELETE CASCADE,
  name          TEXT NOT NULL COLLATE NOCASE,
  ext           TEXT NOT NULL,
  size          INTEGER NOT NULL,
  mtime         INTEGER NOT NULL,
  ctime         INTEGER NOT NULL,
  attrs         INTEGER NOT NULL,
  quick_hash    BLOB,
  full_hash     BLOB,
  hashed_at     TEXT,
  first_seen_at TEXT NOT NULL,              -- 初回確認日
  last_seen_at  TEXT NOT NULL,              -- 最終確認日
  UNIQUE(dir_id, name)
);
CREATE INDEX IF NOT EXISTS idx_files_size ON files(size);
CREATE INDEX IF NOT EXISTS idx_files_ext ON files(ext);
CREATE INDEX IF NOT EXISTS idx_files_full_hash ON files(full_hash) WHERE full_hash IS NOT NULL;

-- 名前の部分一致検索（trigram: 3文字以上。1〜2文字は LIKE で探す）
CREATE VIRTUAL TABLE IF NOT EXISTS files_fts USING fts5(name, content='files', content_rowid='id', tokenize='trigram');
CREATE VIRTUAL TABLE IF NOT EXISTS dirs_fts  USING fts5(name, content='dirs',  content_rowid='id', tokenize='trigram');

CREATE TRIGGER IF NOT EXISTS files_ai AFTER INSERT ON files BEGIN
  INSERT INTO files_fts(rowid, name) VALUES (new.id, new.name);
END;
CREATE TRIGGER IF NOT EXISTS files_ad AFTER DELETE ON files BEGIN
  INSERT INTO files_fts(files_fts, rowid, name) VALUES ('delete', old.id, old.name);
END;
CREATE TRIGGER IF NOT EXISTS files_au AFTER UPDATE OF name ON files BEGIN
  INSERT INTO files_fts(files_fts, rowid, name) VALUES ('delete', old.id, old.name);
  INSERT INTO files_fts(rowid, name) VALUES (new.id, new.name);
END;

CREATE TRIGGER IF NOT EXISTS dirs_ai AFTER INSERT ON dirs BEGIN
  INSERT INTO dirs_fts(rowid, name) VALUES (new.id, new.name);
END;
CREATE TRIGGER IF NOT EXISTS dirs_ad AFTER DELETE ON dirs BEGIN
  INSERT INTO dirs_fts(dirs_fts, rowid, name) VALUES ('delete', old.id, old.name);
END;
CREATE TRIGGER IF NOT EXISTS dirs_au AFTER UPDATE OF name ON dirs BEGIN
  INSERT INTO dirs_fts(dirs_fts, rowid, name) VALUES ('delete', old.id, old.name);
  INSERT INTO dirs_fts(rowid, name) VALUES (new.id, new.name);
END;
