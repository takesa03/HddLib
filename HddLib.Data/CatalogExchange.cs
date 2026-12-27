using System.Globalization;
using Microsoft.Data.Sqlite;

namespace HddLib.Data;

/// <summary>取り込み対象の1ボリュームの扱い。</summary>
public enum ImportAction
{
    /// <summary>新しく追加する</summary>
    Add,
    /// <summary>今の記録を置き換える（取り込むほうが新しい）</summary>
    Replace,
    /// <summary>今の記録のほうが新しいので取り込まない</summary>
    SkipOlder,
    /// <summary>取り込むほうは一度もスキャンしていない</summary>
    SkipEmpty,
}

public sealed record ImportPlanItem(long SourceVolumeId, string Uid, string DisplayName, string? HostName, long FileCount, long TotalSize,
    string? SourceScannedAt, string? CurrentScannedAt, ImportAction Action)
{
    public string ActionText => Action switch
    {
        ImportAction.Add => "追加",
        ImportAction.Replace => "置き換え（取り込むほうが新しい）",
        ImportAction.SkipOlder => "取り込まない（今の記録のほうが新しい）",
        _ => "取り込まない（未スキャン）",
    };
}

public sealed record ImportResult(int Added, int Replaced, int Skipped, long Files);

/// <summary>
/// 他の PC で作ったカタログ（.hddlib、中身は同じ形式の SQLite）との受け渡し。
/// ボリュームは uid（ID ファイルの UUID など）で突き合わせ、調査日時が新しいほうを残す。
/// </summary>
public sealed class CatalogExchange
{
    public const string Extension = ".hddlib";

    private readonly CatalogDb _db;

    public CatalogExchange(CatalogDb db) => _db = db;

    /// <summary>カタログ全体を .hddlib ファイルに書き出す。</summary>
    public static string DefaultExportName() => $"{Environment.MachineName}_{DateTime.Now:yyyyMMdd_HHmm}{Extension}";

    public void Export(string path)
    {
        if (File.Exists(path)) File.Delete(path);
        _db.BackupTo(path);
    }

    /// <summary>取り込んだらどうなるかを調べる（DB は変えない）。</summary>
    public IReadOnlyList<ImportPlanItem> Plan(string sourcePath)
    {
        Attach(sourcePath);
        try
        {
            return PlanAttached();
        }
        finally
        {
            Detach();
        }
    }

    /// <summary>取り込む。<paramref name="force"/> なら今の記録のほうが新しくても置き換える。</summary>
    public ImportResult Import(string sourcePath, bool force = false)
    {
        Attach(sourcePath);
        try
        {
            var plan = PlanAttached();
            int added = 0, replaced = 0, skipped = 0;
            long files = 0;
            using var tx = _db.Connection.BeginTransaction();
            foreach (var item in plan)
            {
                var action = item.Action == ImportAction.SkipOlder && force ? ImportAction.Replace : item.Action;
                if (action is ImportAction.SkipOlder or ImportAction.SkipEmpty) { skipped++; continue; }
                files += CopyVolume(tx, item);
                if (action == ImportAction.Add) added++; else replaced++;
            }
            tx.Commit();
            return new ImportResult(added, replaced, skipped, files);
        }
        finally
        {
            Detach();
        }
    }

    /// <summary>
    /// src.volumes sv に当たる、今のカタログのボリュームの id。
    /// UID が同じもの。無ければ、容量だけが変わった同じボリューム（シリアル番号・ファイルシステム・型番・PC が同じもの。候補が1つに決まるときだけ）。
    /// </summary>
    private const string ExistingId = """
        COALESCE((SELECT u.id FROM main.volumes u WHERE u.uid = sv.uid),
          (SELECT CASE WHEN COUNT(*) = 1 THEN MIN(c.id) END
           FROM main.volumes c LEFT JOIN main.hosts ch ON ch.id = c.host_id
           WHERE sv.id_method = 'fingerprint' AND c.id_method = 'fingerprint' AND sv.serial <> 0
             AND c.serial = sv.serial AND c.fs_type IS sv.fs_type AND c.disk_model IS sv.disk_model
             AND ch.name IS (SELECT h.name FROM src.hosts h WHERE h.id = sv.host_id)
             AND NOT EXISTS (SELECT 1 FROM src.volumes o WHERE o.id <> sv.id AND o.id_method = 'fingerprint' AND o.serial = sv.serial)))
        """;

    private List<ImportPlanItem> PlanAttached()
    {
        using var cmd = _db.Command($"""
            SELECT sv.id, sv.uid, sv.display_name, sh.name,
                   (SELECT file_count FROM src.dirs WHERE volume_id = sv.id AND rel_path = ''),
                   (SELECT total_size FROM src.dirs WHERE volume_id = sv.id AND rel_path = ''),
                   sv.last_scanned_at, v.last_scanned_at, v.id
            FROM src.volumes sv
            LEFT JOIN src.hosts sh ON sh.id = sv.host_id
            LEFT JOIN main.volumes v ON v.id = {ExistingId}
            ORDER BY sh.name, sv.display_name
            """);
        using var r = cmd.ExecuteReader();
        var list = new List<ImportPlanItem>();
        while (r.Read())
        {
            string? srcAt = r.IsDBNull(6) ? null : r.GetString(6);
            string? curAt = r.IsDBNull(7) ? null : r.GetString(7);
            bool exists = !r.IsDBNull(8);
            var action = srcAt == null ? ImportAction.SkipEmpty
                : !exists ? ImportAction.Add
                : curAt == null || string.CompareOrdinal(srcAt, curAt) > 0 ? ImportAction.Replace
                : ImportAction.SkipOlder;
            list.Add(new ImportPlanItem(r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? 0 : r.GetInt64(4), r.IsDBNull(5) ? 0 : r.GetInt64(5), srcAt, curAt, action));
        }
        return list;
    }

    /// <summary>1ボリュームの記録を丸ごと写す。表示名・保管場所は、今の記録にあればそちらを残す（このPCで付けた名前を優先）。</summary>
    private long CopyVolume(SqliteTransaction tx, ImportPlanItem item)
    {
        int Exec(string sql, params (string, object?)[] args)
        {
            using var c = _db.Command(sql, args);
            c.Transaction = tx;
            return c.ExecuteNonQuery();
        }
        object? Scalar(string sql, params (string, object?)[] args)
        {
            using var c = _db.Command(sql, args);
            c.Transaction = tx;
            var v = c.ExecuteScalar();
            return v is DBNull ? null : v;
        }

        var src = ("$src", (object?)item.SourceVolumeId);

        // ホスト
        long? hostId = null;
        if (item.HostName != null)
        {
            Exec("INSERT INTO hosts(name, kind) SELECT name, kind FROM src.hosts WHERE name = $n ON CONFLICT(name) DO NOTHING", ("$n", item.HostName));
            hostId = (long?)Scalar("SELECT id FROM hosts WHERE name = $n", ("$n", item.HostName));
        }

        // ボリューム（既存なら中身を消して情報を更新、無ければ追加）
        var existing = (long?)Scalar($"SELECT {ExistingId} FROM src.volumes sv WHERE sv.id = $src", src);
        long vid;
        Exec("DROP TABLE IF EXISTS temp.old_hashes");
        Exec("CREATE TEMP TABLE old_hashes (rel TEXT, name TEXT, size INTEGER, mtime INTEGER, quick_hash BLOB, full_hash BLOB, hashed_at TEXT)");
        if (existing is long id)
        {
            vid = id;
            // 変わっていないファイルのハッシュは、置き換えたあとに戻す（計算し直さなくて済むように）
            Exec("""
                INSERT INTO temp.old_hashes SELECT d.rel_path, f.name, f.size, f.mtime, f.quick_hash, f.full_hash, f.hashed_at
                FROM files f JOIN dirs d ON d.id = f.dir_id WHERE d.volume_id = $v AND f.quick_hash IS NOT NULL
                """, ("$v", vid));
            Exec("DELETE FROM dirs WHERE volume_id = $v", ("$v", vid));
            Exec("DELETE FROM scan_roots WHERE volume_id = $v", ("$v", vid));
            Exec("DELETE FROM ext_stats WHERE volume_id = $v", ("$v", vid));
            Exec("DELETE FROM scan_errors WHERE volume_id = $v", ("$v", vid));
            Exec("""
                UPDATE volumes SET (uid, id_method, label, fs_type, serial, total_bytes, free_bytes, media_kind, disk_model,
                                    last_mount, last_scanned_at, disabled_presets, extra_rules) =
                       (SELECT uid, id_method, label, fs_type, serial, total_bytes, free_bytes, media_kind, disk_model,
                               last_mount, last_scanned_at, disabled_presets, extra_rules FROM src.volumes WHERE id = $src),
                       host_id = $host, last_scan_source = 'import',
                       location_note = COALESCE(location_note, (SELECT location_note FROM src.volumes WHERE id = $src))
                WHERE id = $v
                """, src, ("$host", hostId), ("$v", vid));
        }
        else
        {
            vid = (long)Scalar("""
                INSERT INTO volumes(uid, id_method, label, fs_type, serial, total_bytes, free_bytes, media_kind, disk_model,
                                    display_name, location_note, host_id, last_mount, registered_at, last_scanned_at, last_scan_source,
                                    disabled_presets, extra_rules)
                SELECT uid, id_method, label, fs_type, serial, total_bytes, free_bytes, media_kind, disk_model,
                       display_name, location_note, $host, last_mount, registered_at, last_scanned_at, 'import',
                       disabled_presets, extra_rules
                FROM src.volumes WHERE id = $src
                RETURNING id
                """, src, ("$host", hostId))!;
        }
        var v = ("$v", (object?)vid);

        Exec("INSERT INTO scan_roots(volume_id, rel_path, enabled, last_scanned_at) SELECT $v, rel_path, enabled, last_scanned_at FROM src.scan_roots WHERE volume_id = $src", v, src);
        Exec("INSERT INTO ext_stats(volume_id, ext, file_count, total_size) SELECT $v, ext, file_count, total_size FROM src.ext_stats WHERE volume_id = $src", v, src);
        Exec("INSERT INTO scan_errors(volume_id, rel_path, message, at) SELECT $v, rel_path, message, at FROM src.scan_errors WHERE volume_id = $src", v, src);

        // フォルダ: 新しい id を振り、古い id との対応表で親子と中身をつなぐ
        Exec("""
            INSERT INTO dirs(volume_id, name, rel_path, total_size, file_count, signature, last_scanned_at)
            SELECT $v, name, rel_path, total_size, file_count, signature, last_scanned_at FROM src.dirs WHERE volume_id = $src
            """, v, src);
        Exec("DROP TABLE IF EXISTS temp.dir_map");
        Exec("CREATE TEMP TABLE dir_map (old INTEGER PRIMARY KEY, new INTEGER NOT NULL)");
        Exec("""
            INSERT INTO temp.dir_map(old, new)
            SELECT s.id, d.id FROM src.dirs s JOIN main.dirs d ON d.volume_id = $v AND d.rel_path = s.rel_path
            WHERE s.volume_id = $src
            """, v, src);
        Exec("""
            UPDATE dirs SET parent_id = (
                SELECT mp.new FROM temp.dir_map m JOIN src.dirs s ON s.id = m.old JOIN temp.dir_map mp ON mp.old = s.parent_id
                WHERE m.new = dirs.id)
            WHERE volume_id = $v
            """, v);
        var files = Exec("""
            INSERT INTO files(dir_id, name, ext, size, mtime, ctime, attrs, quick_hash, full_hash, hashed_at, first_seen_at, last_seen_at)
            SELECT m.new, f.name, f.ext, f.size, f.mtime, f.ctime, f.attrs, f.quick_hash, f.full_hash, f.hashed_at, f.first_seen_at, f.last_seen_at
            FROM src.files f JOIN temp.dir_map m ON m.old = f.dir_id
            """);
        Exec("DROP TABLE temp.dir_map");

        Exec($"""
            UPDATE files SET (quick_hash, full_hash, hashed_at) = (
                SELECT o.quick_hash, o.full_hash, o.hashed_at FROM temp.old_hashes o JOIN dirs d ON d.id = files.dir_id
                WHERE o.rel = d.rel_path AND o.name = files.name AND o.size = files.size AND abs(o.mtime - files.mtime) <= {ScanWriter.MtimeTolerance})
            WHERE quick_hash IS NULL AND dir_id IN (SELECT id FROM dirs WHERE volume_id = $v)
              AND EXISTS (SELECT 1 FROM temp.old_hashes o JOIN dirs d ON d.id = files.dir_id
                          WHERE o.rel = d.rel_path AND o.name = files.name AND o.size = files.size AND abs(o.mtime - files.mtime) <= {ScanWriter.MtimeTolerance})
            """, v);
        Exec("DROP TABLE temp.old_hashes");
        return files;
    }

    private void Attach(string sourcePath)
    {
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("取り込むファイルが見つかりません", sourcePath);
        if (Path.GetFullPath(sourcePath).Equals(Path.GetFullPath(_db.Path), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("今使っている DB 自身は取り込めません");
        try { _db.Exec("ATTACH DATABASE $p AS src", ("$p", sourcePath)); }
        catch (SqliteException ex) { throw new InvalidDataException("HddLib のカタログではありません: " + ex.Message); }
        try
        {
            try { _db.Scalar("SELECT COUNT(*) FROM src.sqlite_master"); }
            catch (SqliteException ex) { throw new InvalidDataException("HddLib のカタログではありません: " + ex.Message); }
            if (_db.Scalar("SELECT name FROM src.sqlite_master WHERE name = 'meta'") == null)
                throw new InvalidDataException("HddLib のカタログではありません");
            var ver = _db.Scalar("SELECT value FROM src.meta WHERE key = 'schema_version'") as string
                ?? throw new InvalidDataException("HddLib のカタログではありません");
            if (int.Parse(ver, CultureInfo.InvariantCulture) != CatalogDb.SchemaVersion)
                throw new InvalidDataException($"カタログの版が違います（取り込むファイル: {ver}、このアプリ: {CatalogDb.SchemaVersion}）");
        }
        catch
        {
            Detach();
            throw;
        }
    }

    private void Detach() => _db.Exec("DETACH DATABASE src");
}
