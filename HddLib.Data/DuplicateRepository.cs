using System.IO.Hashing;
using System.Text;
using HddLib.Core.Hashing;
using Microsoft.Data.Sqlite;

namespace HddLib.Data;

/// <summary>中身が同じと思われるファイルのまとまり。</summary>
/// <param name="Confirmed">全員の全体ハッシュが一致している（中身が同じと確定）</param>
/// <param name="Mixed">全体ハッシュが違うものが混じっている（部分ハッシュだけ偶然一致）</param>
public sealed record DuplicateGroup(long Size, byte[] QuickHash, string SampleName, int Count, int VolumeCount, int HashedCount, bool Confirmed, bool Mixed)
{
    /// <summary>1つを残して消せば空く容量。</summary>
    public long Wasted => Size * (Count - 1);
    public bool SameVolumeOnly => VolumeCount == 1;
    public string Status => Mixed ? "中身が違うものあり" : Confirmed ? "確定（全体ハッシュ一致）" : "候補（部分ハッシュ一致）";
    public string Where => VolumeCount == 1 ? "同じボリューム内" : $"{VolumeCount} ボリュームに分散";
}

/// <summary>中身（名前とサイズの構成）が同じフォルダのまとまり。</summary>
public sealed record FolderGroup(byte[] Signature, string SampleName, int Count, long TotalSize, long FileCount, int VolumeCount)
{
    public long Wasted => TotalSize * (Count - 1);
    public string Where => VolumeCount == 1 ? "同じボリューム内" : $"{VolumeCount} ボリュームに分散";
}

public sealed record FolderHit(long DirId, long VolumeId, string VolumeName, string? LastMount, string RelPath, long TotalSize, long FileCount)
{
    public string FullPath => LastMount is { } m ? Path.Combine(m, RelPath) : RelPath;
}

/// <summary>ハッシュを計算する対象。</summary>
public sealed record HashTarget(long FileId, long VolumeId, string Path, long Size);

/// <summary>ボリュームごとの「他のボリュームに同じものが無いファイル」の集計。</summary>
public sealed record UniqueSummary(long VolumeId, string VolumeName, long UniqueCount, long UniqueSize, long TotalCount, long TotalSize)
{
    public double UniqueRatio => TotalSize == 0 ? 0 : (double)UniqueSize / TotalSize;
}

/// <summary>重複検出（ファイル・フォルダ）と、バックアップの無いファイルの調査。</summary>
public sealed class DuplicateRepository
{
    private const string HitColumns = """
        f.id, v.id, v.display_name, v.media_kind, v.last_mount, v.location_note,
        d.rel_path, f.name, f.ext, f.size, f.mtime, f.first_seen_at, f.last_seen_at
        """;

    private readonly CatalogDb _db;

    public DuplicateRepository(CatalogDb db) => _db = db;

    // ---- ハッシュの計算対象 ----

    /// <summary>
    /// 部分ハッシュがまだ無い、同じサイズのファイルが他にもあるファイル（重複の可能性があるもの）。
    /// つながっているボリュームのものだけ。読むとダウンロードが始まるクラウドのファイルは除く。
    /// </summary>
    public IReadOnlyList<HashTarget> PendingQuickHash(IReadOnlyDictionary<long, string> onlineMounts, long minSize = 1)
        => Targets(onlineMounts, $"""
            f.quick_hash IS NULL AND f.size >= $min
            AND f.size IN (SELECT size FROM files WHERE size >= $min GROUP BY size HAVING COUNT(*) > 1)
            """, ("$min", minSize));

    /// <summary>グループのうち、全体ハッシュがまだ無いもの（つながっているボリュームのものだけ）。</summary>
    public IReadOnlyList<HashTarget> PendingFullHash(IReadOnlyDictionary<long, string> onlineMounts, long size, byte[] quickHash)
        => Targets(onlineMounts, "f.full_hash IS NULL AND f.size = $size AND f.quick_hash = $qh", ("$size", size), ("$qh", quickHash));

    private List<HashTarget> Targets(IReadOnlyDictionary<long, string> onlineMounts, string where, params (string, object?)[] args)
    {
        using var cmd = _db.Command($"""
            SELECT f.id, d.volume_id, d.rel_path, f.name, f.size, f.attrs
            FROM files f JOIN dirs d ON d.id = f.dir_id
            WHERE {where}
            ORDER BY d.volume_id, d.rel_path, f.name
            """, args);
        using var r = cmd.ExecuteReader();
        var list = new List<HashTarget>();
        while (r.Read())
        {
            if (!onlineMounts.TryGetValue(r.GetInt64(1), out var mount)) continue;
            if (FileHasher.ShouldNotRead((int)r.GetInt64(5))) continue;
            var rel = r.GetString(2);
            var path = Path.Combine(mount, rel.Length == 0 ? r.GetString(3) : rel + "\\" + r.GetString(3));
            list.Add(new HashTarget(r.GetInt64(0), r.GetInt64(1), path, r.GetInt64(4)));
        }
        return list;
    }

    public void SaveQuickHashes(IEnumerable<(long FileId, byte[] Hash)> hashes) => SaveHashes("quick_hash", hashes);
    public void SaveFullHashes(IEnumerable<(long FileId, byte[] Hash)> hashes) => SaveHashes("full_hash", hashes);

    private void SaveHashes(string column, IEnumerable<(long FileId, byte[] Hash)> hashes)
    {
        using var tx = _db.Connection.BeginTransaction();
        using var cmd = _db.Command($"UPDATE files SET {column} = $h, hashed_at = $now WHERE id = $id");
        cmd.Transaction = tx;
        var hp = cmd.Parameters.Add("$h", SqliteType.Blob);
        var ip = cmd.Parameters.Add("$id", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$now", CatalogDb.Now());
        foreach (var (id, h) in hashes)
        {
            hp.Value = h;
            ip.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // ---- ファイルの重複 ----

    /// <summary>部分ハッシュ（とサイズ）が一致するまとまり。無駄な容量の大きい順。</summary>
    public IReadOnlyList<DuplicateGroup> FileGroups(bool crossVolumeOnly = false, bool sameVolumeOnly = false, int limit = 2000)
    {
        var having = crossVolumeOnly ? "AND COUNT(DISTINCT d.volume_id) > 1" : sameVolumeOnly ? "AND COUNT(DISTINCT d.volume_id) = 1" : "";
        using var cmd = _db.Command($"""
            SELECT f.size, f.quick_hash, MIN(f.name), COUNT(*), COUNT(DISTINCT d.volume_id),
                   COUNT(f.full_hash), COUNT(DISTINCT f.full_hash)
            FROM files f JOIN dirs d ON d.id = f.dir_id
            WHERE f.quick_hash IS NOT NULL AND f.size > 0
            GROUP BY f.size, f.quick_hash
            HAVING COUNT(*) > 1 {having}
            ORDER BY f.size * (COUNT(*) - 1) DESC
            LIMIT $limit
            """, ("$limit", limit));
        using var r = cmd.ExecuteReader();
        var list = new List<DuplicateGroup>();
        while (r.Read())
        {
            int count = r.GetInt32(3), hashed = r.GetInt32(5), distinct = r.GetInt32(6);
            list.Add(new DuplicateGroup(r.GetInt64(0), (byte[])r[1], r.GetString(2), count, r.GetInt32(4), hashed,
                Confirmed: hashed == count && distinct == 1, Mixed: distinct > 1));
        }
        return list;
    }

    /// <summary>まとまりに入っているファイル。</summary>
    public IReadOnlyList<FileHit> GroupMembers(long size, byte[] quickHash)
    {
        using var cmd = _db.Command($"""
            SELECT {HitColumns}
            FROM files f JOIN dirs d ON d.id = f.dir_id JOIN volumes v ON v.id = d.volume_id
            WHERE f.size = $size AND f.quick_hash = $qh
            ORDER BY v.display_name, d.rel_path, f.name
            """, ("$size", size), ("$qh", quickHash));
        return ReadHits(cmd);
    }

    /// <summary>重複の集計: まとまりの数・無駄な容量・部分ハッシュ待ち（未接続）の件数。</summary>
    public (long Groups, long Wasted, long SameVolumeWasted, long PendingOffline) Summary(IReadOnlyDictionary<long, string> onlineMounts)
    {
        long groups = 0, wasted = 0, sameVol = 0;
        using (var cmd = _db.Command("""
            SELECT f.size, COUNT(*), COUNT(DISTINCT d.volume_id) FROM files f JOIN dirs d ON d.id = f.dir_id
            WHERE f.quick_hash IS NOT NULL AND f.size > 0 GROUP BY f.size, f.quick_hash HAVING COUNT(*) > 1
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                groups++;
                var w = r.GetInt64(0) * (r.GetInt64(1) - 1);
                wasted += w;
                if (r.GetInt64(2) == 1) sameVol += w;
            }

        long pending = 0;
        using (var cmd = _db.Command("""
            SELECT d.volume_id, COUNT(*) FROM files f JOIN dirs d ON d.id = f.dir_id
            WHERE f.quick_hash IS NULL AND f.size > 0 AND f.size IN (SELECT size FROM files WHERE size > 0 GROUP BY size HAVING COUNT(*) > 1)
            GROUP BY d.volume_id
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                if (!onlineMounts.ContainsKey(r.GetInt64(0))) pending += r.GetInt64(1);
        return (groups, wasted, sameVol, pending);
    }

    // ---- フォルダの重複 ----

    /// <summary>
    /// ボリュームのフォルダの署名を計算し直す。署名は配下のファイル（相対パス・サイズ）の構成から作り、フォルダ自身の名前は含めない。
    /// 名前とサイズだけで作るので、未接続のボリュームでも比べられる。
    /// </summary>
    public void RecomputeFolderSignatures(long volumeId)
    {
        var dirs = new Dictionary<long, (long? Parent, string Name, int Depth)>();
        using (var cmd = _db.Command("SELECT id, parent_id, name, rel_path FROM dirs WHERE volume_id = $v", ("$v", volumeId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var rel = r.GetString(3);
                dirs[r.GetInt64(0)] = (r.IsDBNull(1) ? null : r.GetInt64(1), r.GetString(2), rel.Length == 0 ? 0 : rel.Count(c => c == '\\') + 1);
            }

        var entries = dirs.Keys.ToDictionary(k => k, _ => new List<string>());
        using (var cmd = _db.Command("SELECT f.dir_id, f.name, f.size FROM files f JOIN dirs d ON d.id = f.dir_id WHERE d.volume_id = $v", ("$v", volumeId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                entries[r.GetInt64(0)].Add($"f|{r.GetString(1).ToLowerInvariant()}|{r.GetInt64(2)}");

        var sigs = new Dictionary<long, byte[]>();
        foreach (var (id, d) in dirs.OrderByDescending(x => x.Value.Depth))
        {
            var list = entries[id];
            list.Sort(StringComparer.Ordinal);
            var h = new XxHash128();
            foreach (var e in list) h.Append(Encoding.UTF8.GetBytes(e + "\n"));
            sigs[id] = h.GetCurrentHash();
            if (d.Parent is long p && entries.TryGetValue(p, out var pe))
                pe.Add($"d|{d.Name.ToLowerInvariant()}|{Convert.ToHexString(sigs[id])}");
        }

        using var tx = _db.Connection.BeginTransaction();
        using var upd = _db.Command("UPDATE dirs SET signature = $s WHERE id = $id");
        upd.Transaction = tx;
        var sp = upd.Parameters.Add("$s", SqliteType.Blob);
        var ip = upd.Parameters.Add("$id", SqliteType.Integer);
        foreach (var (id, s) in sigs)
        {
            sp.Value = s;
            ip.Value = id;
            upd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// 中身が同じフォルダのまとまり（無駄な容量の大きい順）。
    /// 親フォルダどうしも同じ場合（丸ごとコピーの内側）は、親のまとまりだけを出す。
    /// </summary>
    public IReadOnlyList<FolderGroup> FolderGroups(int limit = 1000)
    {
        var groups = new List<FolderGroup>();
        var dupSigs = new HashSet<string>();
        using (var cmd = _db.Command("""
            SELECT signature, MIN(name), COUNT(*), MAX(total_size), MAX(file_count), COUNT(DISTINCT volume_id)
            FROM dirs WHERE signature IS NOT NULL AND file_count > 0
            GROUP BY signature HAVING COUNT(*) > 1
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var sig = (byte[])r[0];
                dupSigs.Add(Convert.ToHexString(sig));
                groups.Add(new FolderGroup(sig, r.GetString(1), r.GetInt32(2), r.GetInt64(3), r.GetInt64(4), r.GetInt32(5)));
            }

        // 内側のまとまりを除く: メンバー全員の親が、同じ署名どうし（＝親もまとまり）なら内側
        var inner = new HashSet<string>();
        using (var cmd = _db.Command("""
            SELECT c.signature, p.signature FROM dirs c JOIN dirs p ON p.id = c.parent_id
            WHERE c.signature IS NOT NULL AND c.file_count > 0
            """))
        using (var r = cmd.ExecuteReader())
        {
            var parentsBySig = new Dictionary<string, HashSet<string>>();
            while (r.Read())
            {
                var cs = Convert.ToHexString((byte[])r[0]);
                if (!dupSigs.Contains(cs)) continue;
                var ps = r.IsDBNull(1) ? "" : Convert.ToHexString((byte[])r[1]);
                if (!parentsBySig.TryGetValue(cs, out var set)) parentsBySig[cs] = set = new HashSet<string>();
                set.Add(ps);
            }
            foreach (var (cs, ps) in parentsBySig)
                if (ps.Count == 1 && ps.First() is { Length: > 0 } only && dupSigs.Contains(only)) inner.Add(cs);
        }

        return groups.Where(g => !inner.Contains(Convert.ToHexString(g.Signature)))
                     .OrderByDescending(g => g.Wasted).Take(limit).ToList();
    }

    public IReadOnlyList<FolderHit> FolderMembers(byte[] signature)
    {
        using var cmd = _db.Command("""
            SELECT d.id, v.id, v.display_name, v.last_mount, d.rel_path, d.total_size, d.file_count
            FROM dirs d JOIN volumes v ON v.id = d.volume_id
            WHERE d.signature = $s AND d.file_count > 0
            ORDER BY v.display_name, d.rel_path
            """, ("$s", signature));
        using var r = cmd.ExecuteReader();
        var list = new List<FolderHit>();
        while (r.Read())
            list.Add(new FolderHit(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4), r.GetInt64(5), r.GetInt64(6)));
        return list;
    }

    // ---- バックアップの無いファイル ----

    /// <summary>
    /// 他のボリュームに同じもの（名前とサイズが同じ、または部分ハッシュとサイズが同じ）が無いファイル。
    /// そのボリュームが壊れたら失われるもの。
    /// </summary>
    private const string UniqueCondition = """
        f.size > 0 AND NOT EXISTS (
          SELECT 1 FROM files g JOIN dirs gd ON gd.id = g.dir_id
          WHERE g.size = f.size AND gd.volume_id <> d.volume_id
            AND (g.name = f.name COLLATE NOCASE OR (f.quick_hash IS NOT NULL AND g.quick_hash = f.quick_hash)))
        """;

    public IReadOnlyList<UniqueSummary> UniqueSummaries()
    {
        using var cmd = _db.Command($"""
            SELECT v.id, v.display_name,
                   SUM(CASE WHEN {UniqueCondition} THEN 1 ELSE 0 END),
                   SUM(CASE WHEN {UniqueCondition} THEN f.size ELSE 0 END),
                   COUNT(*), SUM(f.size)
            FROM files f JOIN dirs d ON d.id = f.dir_id JOIN volumes v ON v.id = d.volume_id
            GROUP BY v.id ORDER BY v.display_name
            """);
        using var r = cmd.ExecuteReader();
        var list = new List<UniqueSummary>();
        while (r.Read())
            list.Add(new UniqueSummary(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)));
        return list;
    }

    public IReadOnlyList<FileHit> UniqueFiles(long volumeId, int limit = 5000)
    {
        using var cmd = _db.Command($"""
            SELECT {HitColumns}
            FROM files f JOIN dirs d ON d.id = f.dir_id JOIN volumes v ON v.id = d.volume_id
            WHERE d.volume_id = $v AND {UniqueCondition}
            ORDER BY f.size DESC LIMIT $limit
            """, ("$v", volumeId), ("$limit", limit));
        return ReadHits(cmd);
    }

    private static List<FileHit> ReadHits(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        var list = new List<FileHit>();
        while (r.Read())
            list.Add(new FileHit(r.GetInt64(0), r.GetInt64(1), r.GetString(2), VolumeRepository.ParseKind(r.GetString(3)),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                r.GetString(6), r.GetString(7), r.GetString(8), r.GetInt64(9), r.GetInt64(10), r.GetString(11), r.GetString(12)));
        return list;
    }
}
