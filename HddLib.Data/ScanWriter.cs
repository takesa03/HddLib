using HddLib.Core.Scanning;
using Microsoft.Data.Sqlite;

namespace HddLib.Data;

/// <summary>スキャンを DB に反映した結果。</summary>
public sealed record ApplyResult(long Added, long Changed, long Unchanged, long Removed, long DirsRemoved, long Errors);

/// <summary>
/// スキャン結果を受け取り、DB を最新の状態にする。
/// スキャン中は一時テーブルに貯め、<see cref="Complete"/> で既存の内容と突き合わせて差分だけを反映する。
/// 対象は <c>scopeRel</c> フォルダとその配下だけで、それ以外のフォルダには触らない（部分スキャン）。
/// 変わっていないファイルは記録（ハッシュ・初回確認日）をそのまま残し、無くなったものは削除する。
/// アクセスできずに飛ばしたフォルダの中の記録は、消さずに前回のまま残す。
/// </summary>
public sealed class ScanWriter : IScanSink, IDisposable
{
    /// <summary>更新日時の比較の許容差（exFAT・FAT・SMB の分解能の違いを吸収）。FILETIME で 2 秒。</summary>
    public const long MtimeTolerance = 2 * 10_000_000;

    private readonly CatalogDb _db;
    private readonly long _volumeId;
    private readonly string _scope;
    private readonly string _now;
    private readonly bool _replaceExtStats;
    private readonly IReadOnlyCollection<string> _protectedRels;
    private readonly SqliteTransaction _tx;
    private readonly SqliteCommand _insDir;
    private readonly SqliteCommand _insFile;
    private readonly HashSet<string> _stagedDirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Count, long Size)> _otherExts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Rel, string Message)> _errors = new();
    private bool _done;

    /// <param name="scopeRel">スキャンしたフォルダ（ボリュームのルートからの相対パス。'' はボリューム全体）</param>
    /// <param name="now">今回の調査日時（<see cref="CatalogDb.Now"/>）</param>
    /// <param name="replaceExtStats">管理対象外の拡張子の集計を置き換えるか（スキャン対象フォルダすべてを調べたとき）</param>
    /// <param name="scanRoots">ボリュームのスキャン対象フォルダ。中身が空でもツリーから消さない</param>
    public ScanWriter(CatalogDb db, long volumeId, string scopeRel, string now, bool replaceExtStats, IEnumerable<string> scanRoots)
    {
        _db = db;
        _volumeId = volumeId;
        _scope = scopeRel.Trim('\\');
        _now = now;
        _replaceExtStats = replaceExtStats;

        var prot = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "" };
        foreach (var r in scanRoots.Append(_scope))
            for (string? p = r.Trim('\\'); p != null; p = ParentOf(p)) prot.Add(p);
        _protectedRels = prot;

        _db.Exec("""
            CREATE TEMP TABLE IF NOT EXISTS s_dirs (rel TEXT PRIMARY KEY COLLATE NOCASE, parent_rel TEXT COLLATE NOCASE, name TEXT NOT NULL, depth INTEGER NOT NULL);
            CREATE TEMP TABLE IF NOT EXISTS s_files (dir_rel TEXT NOT NULL COLLATE NOCASE, name TEXT NOT NULL, ext TEXT NOT NULL, size INTEGER NOT NULL,
                                                     mtime INTEGER NOT NULL, ctime INTEGER NOT NULL, attrs INTEGER NOT NULL);
            CREATE TEMP TABLE IF NOT EXISTS s_errors (rel TEXT PRIMARY KEY COLLATE NOCASE);
            DELETE FROM s_dirs;
            DELETE FROM s_files;
            DELETE FROM s_errors;
            """);

        _tx = _db.Connection.BeginTransaction();
        _insDir = Prepare("INSERT OR IGNORE INTO s_dirs(rel, parent_rel, name, depth) VALUES ($rel, $parent, $name, $depth)", "$rel", "$parent", "$name", "$depth");
        _insFile = Prepare("INSERT INTO s_files(dir_rel, name, ext, size, mtime, ctime, attrs) VALUES ($d, $n, $e, $s, $m, $c, $a)",
            "$d", "$n", "$e", "$s", "$m", "$c", "$a");
    }

    private SqliteCommand Prepare(string sql, params string[] names)
    {
        var cmd = _db.Command(sql);
        cmd.Transaction = _tx;
        foreach (var n in names) cmd.Parameters.Add(new SqliteParameter(n, DBNull.Value));
        cmd.Prepare();
        return cmd;
    }

    public void OnDirectory(string relPath) => StageDir(relPath.Trim('\\'));

    private void StageDir(string rel)
    {
        if (!_stagedDirs.Add(rel)) return;
        // 範囲内の親がまだ無ければ先に入れる（例外ルールで中だけ辿ったフォルダの下に記録対象があった場合）
        string? parent = ParentOf(rel);
        if (parent != null && IsInScope(parent) && !_stagedDirs.Contains(parent)) StageDir(parent);

        _insDir.Parameters[0].Value = rel;
        _insDir.Parameters[1].Value = (object?)parent ?? DBNull.Value;
        _insDir.Parameters[2].Value = NameOf(rel);
        _insDir.Parameters[3].Value = Depth(rel);
        _insDir.ExecuteNonQuery();
    }

    public void OnFile(in ScannedFile f)
    {
        if (!_stagedDirs.Contains(f.DirRel)) StageDir(f.DirRel);
        _insFile.Parameters[0].Value = f.DirRel;
        _insFile.Parameters[1].Value = f.Name;
        _insFile.Parameters[2].Value = f.Ext;
        _insFile.Parameters[3].Value = f.Size;
        _insFile.Parameters[4].Value = f.Mtime;
        _insFile.Parameters[5].Value = f.Ctime;
        _insFile.Parameters[6].Value = f.Attributes;
        _insFile.ExecuteNonQuery();
    }

    public void OnOtherExtension(string ext, long size)
    {
        _otherExts.TryGetValue(ext, out var v);
        _otherExts[ext] = (v.Count + 1, v.Size + size);
    }

    public void OnError(string relPath, string message) => _errors.Add((relPath.Trim('\\'), message));

    /// <summary>スキャンを打ち切ったときに呼ぶ。DB は何も変わらない。</summary>
    public void Abort()
    {
        if (_done) return;
        _done = true;
        _tx.Rollback();
    }

    /// <summary>集めた結果を DB に反映する。スキャン開始フォルダ自体を読めなかったときは何も変えずに例外。</summary>
    public ApplyResult Complete()
    {
        if (_done) throw new InvalidOperationException("すでに終了しています");
        if (_errors.Any(e => e.Rel.Equals(_scope, StringComparison.OrdinalIgnoreCase)))
        {
            var msg = _errors.First(e => e.Rel.Equals(_scope, StringComparison.OrdinalIgnoreCase)).Message;
            Abort();
            throw new IOException($"スキャンするフォルダを読めませんでした（DB は変更していません）: {msg}");
        }
        _done = true;

        var v = ("$v", (object?)_volumeId);
        var now = ("$now", (object?)_now);
        var scope = ("$scope", (object?)_scope);

        foreach (var (rel, _) in _errors) Exec("INSERT OR IGNORE INTO s_errors(rel) VALUES ($r)", ("$r", rel));

        // 範囲の上のフォルダ（スキャン対象フォルダの親たち）が無ければ作る
        EnsureAncestors();

        // フォルダ: 新しいものを追加して調査日を付け、親を結び付ける
        Exec("""
            INSERT INTO dirs(volume_id, name, rel_path, last_scanned_at)
            SELECT $v, name, rel, $now FROM s_dirs WHERE true ORDER BY depth
            ON CONFLICT(volume_id, rel_path) DO UPDATE SET last_scanned_at = excluded.last_scanned_at, name = excluded.name
            """, v, now);
        Exec("""
            UPDATE dirs SET parent_id = (
                SELECT p.id FROM s_dirs s JOIN dirs p ON p.volume_id = $v AND p.rel_path = s.parent_rel
                WHERE s.rel = dirs.rel_path)
            WHERE volume_id = $v AND rel_path <> '' AND rel_path IN (SELECT rel FROM s_dirs)
            """, v);

        // ファイル: 件数を数えてから、追加・更新する
        const string joined = """
            FROM s_files sf
            JOIN dirs d ON d.volume_id = $v AND d.rel_path = sf.dir_rel
            LEFT JOIN files f ON f.dir_id = d.id AND f.name = sf.name
            """;
        string differs = $"(f.size <> sf.size OR abs(f.mtime - sf.mtime) > {MtimeTolerance})";
        long added = Count($"SELECT COUNT(*) {joined} WHERE f.id IS NULL", v);
        long changed = Count($"SELECT COUNT(*) {joined} WHERE f.id IS NOT NULL AND {differs}", v);
        long total = Count("SELECT COUNT(*) FROM s_files");

        string changedExpr = $"(files.size <> excluded.size OR abs(files.mtime - excluded.mtime) > {MtimeTolerance})";
        Exec($"""
            INSERT INTO files(dir_id, name, ext, size, mtime, ctime, attrs, first_seen_at, last_seen_at)
            SELECT d.id, sf.name, sf.ext, sf.size, sf.mtime, sf.ctime, sf.attrs, $now, $now
            FROM s_files sf JOIN dirs d ON d.volume_id = $v AND d.rel_path = sf.dir_rel
            WHERE true
            ON CONFLICT(dir_id, name) DO UPDATE SET
              quick_hash = CASE WHEN {changedExpr} THEN NULL ELSE files.quick_hash END,
              full_hash  = CASE WHEN {changedExpr} THEN NULL ELSE files.full_hash END,
              hashed_at  = CASE WHEN {changedExpr} THEN NULL ELSE files.hashed_at END,
              name = excluded.name, ext = excluded.ext, size = excluded.size, mtime = excluded.mtime, ctime = excluded.ctime,
              attrs = excluded.attrs, last_seen_at = excluded.last_seen_at
            """, v, now);

        // 範囲内で今回見つからなかったファイル・フォルダを削除する（読めなかったフォルダの中は残す）
        const string inScope = "($scope = '' OR d.rel_path = $scope OR substr(d.rel_path, 1, length($scope) + 1) = $scope || '\\')";
        const string notErrored = "NOT EXISTS (SELECT 1 FROM s_errors e WHERE d.rel_path = e.rel OR substr(d.rel_path, 1, length(e.rel) + 1) = e.rel || '\\')";
        // （調査日時は秒単位なので、同じ秒に2回スキャンしても正しく判定できるよう、今回の一覧に無いもので判定する）
        Exec("CREATE INDEX IF NOT EXISTS temp.s_files_key ON s_files(dir_rel, name COLLATE NOCASE)");
        long removed = Exec($"""
            DELETE FROM files WHERE id IN (
              SELECT f.id FROM files f JOIN dirs d ON d.id = f.dir_id
              WHERE d.volume_id = $v AND {inScope} AND {notErrored}
                AND NOT EXISTS (SELECT 1 FROM s_files sf WHERE sf.dir_rel = d.rel_path AND sf.name = f.name COLLATE NOCASE))
            """, v, scope);
        long dirsRemoved = Exec($"""
            DELETE FROM dirs WHERE id IN (
              SELECT d.id FROM dirs d
              WHERE d.volume_id = $v AND {inScope} AND {notErrored}
                AND NOT EXISTS (SELECT 1 FROM s_dirs s WHERE s.rel = d.rel_path))
            """, v, scope);

        // 飛ばしたフォルダの記録（範囲内を置き換え）
        Exec("DELETE FROM scan_errors WHERE volume_id = $v AND ($scope = '' OR rel_path = $scope OR substr(rel_path, 1, length($scope) + 1) = $scope || '\\')", v, scope);
        foreach (var (rel, msg) in _errors)
            Exec("INSERT INTO scan_errors(volume_id, rel_path, message, at) VALUES ($v, $r, $m, $now)", v, ("$r", rel), ("$m", msg), now);

        if (_replaceExtStats)
        {
            // 呼び出し側がボリューム全体のスキャンの前に消しておき、スキャン対象フォルダごとに足し込む
            foreach (var (ext, (count, size)) in _otherExts)
                Exec("""
                    INSERT INTO ext_stats(volume_id, ext, file_count, total_size) VALUES ($v, $e, $c, $s)
                    ON CONFLICT(volume_id, ext) DO UPDATE SET file_count = file_count + excluded.file_count, total_size = total_size + excluded.total_size
                    """, v, ("$e", ext), ("$c", count), ("$s", size));
        }

        dirsRemoved += RecalculateDirs();

        _tx.Commit();
        return new ApplyResult(added, changed, total - added - changed, removed, dirsRemoved, _errors.Count);
    }

    /// <summary>
    /// フォルダごとの合計を計算し直し、管理対象のファイルが無いフォルダを消す（スキャン対象フォルダとその親、読めなかったフォルダは残す）。
    /// </summary>
    private long RecalculateDirs()
    {
        var errored = _errors.Select(e => e.Rel).ToList();
        return DirAggregates.Recalculate(_db.Connection, _tx, _volumeId, rel => _protectedRels.Contains(rel) ||
            errored.Any(e => rel.Equals(e, StringComparison.OrdinalIgnoreCase) || e.StartsWith(rel + "\\", StringComparison.OrdinalIgnoreCase)));
    }

    private void EnsureAncestors()
    {
        // '' から範囲の親までを順に作る
        var chain = new List<string> { "" };
        if (_scope.Length > 0)
        {
            var parts = _scope.Split('\\');
            for (int i = 1; i < parts.Length; i++) chain.Add(string.Join('\\', parts.Take(i)));
        }
        long? parentId = null;
        foreach (var rel in chain)
        {
            if (rel.Equals(_scope, StringComparison.OrdinalIgnoreCase)) break;
            using var sel = Cmd("SELECT id FROM dirs WHERE volume_id = $v AND rel_path = $r", ("$v", _volumeId), ("$r", rel));
            var id = sel.ExecuteScalar();
            if (id == null)
            {
                using var ins = Cmd("INSERT INTO dirs(volume_id, parent_id, name, rel_path) VALUES ($v, $p, $n, $r) RETURNING id",
                    ("$v", _volumeId), ("$p", parentId), ("$n", NameOf(rel)), ("$r", rel));
                id = ins.ExecuteScalar();
            }
            parentId = (long)id!;
        }
    }

    private bool IsInScope(string rel)
        => _scope.Length == 0 || rel.Equals(_scope, StringComparison.OrdinalIgnoreCase) ||
           rel.StartsWith(_scope + "\\", StringComparison.OrdinalIgnoreCase);

    public static string? ParentOf(string rel)
    {
        if (rel.Length == 0) return null;
        int i = rel.LastIndexOf('\\');
        return i < 0 ? "" : rel[..i];
    }

    private static string NameOf(string rel) => rel.Length == 0 ? "" : rel[(rel.LastIndexOf('\\') + 1)..];

    private static int Depth(string rel) => rel.Length == 0 ? 0 : rel.Count(c => c == '\\') + 1;

    private SqliteCommand Cmd(string sql, params (string, object?)[] args)
    {
        var cmd = _db.Command(sql, args);
        cmd.Transaction = _tx;
        return cmd;
    }

    private int Exec(string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(sql, args);
        return cmd.ExecuteNonQuery();
    }

    private long Count(string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(sql, args);
        return (long)cmd.ExecuteScalar()!;
    }

    public void Dispose()
    {
        if (!_done) Abort();
        _insDir.Dispose();
        _insFile.Dispose();
        _tx.Dispose();
    }
}
