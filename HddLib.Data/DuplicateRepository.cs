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

/// <summary>重複を調べる範囲（ボリュームとその中のフォルダ。RelPath が空ならボリューム全体）。</summary>
public sealed record DupScope(long VolumeId, string RelPath, string Label);

/// <summary>重複・バックアップ無しの一覧の絞り込み条件。</summary>
public sealed record DupFilter
{
    /// <summary>名前・フォルダに含まれる語（空白区切りは AND、or / | で OR）。</summary>
    public string? Text { get; init; }
    /// <summary>ファイルは1つのサイズ、フォルダは1つの容量の下限。</summary>
    public long MinSize { get; init; }
    /// <summary>0: すべて、1: 同じボリューム内だけ、2: 別ボリュームにまたがるものだけ。</summary>
    public int Spread { get; init; }
    /// <summary>0: すべて、1: 確定、2: 候補（部分ハッシュだけ一致）、3: 中身が違うものあり。</summary>
    public int Status { get; init; }
    /// <summary>このフォルダに関係するものだけ。</summary>
    public DupScope? Scope { get; init; }
    /// <summary>true ならフォルダの中どうしの重複だけ（外にあるコピーは数えない）。</summary>
    public bool InsideOnly { get; init; }

    public static readonly DupFilter None = new();
}

/// <summary>ファイルの重複の一覧と、絞り込んだ全体の集計（一覧は上位だけ）。</summary>
public sealed record FileDupResult(IReadOnlyList<DuplicateGroup> Groups, long TotalGroups, long Wasted, long SameVolumeWasted);

/// <summary>範囲の中のフォルダ（フォルダ別に見る画面のツリー用）。</summary>
public sealed record ScopeDir(long DirId, string RelPath, string Name);

/// <summary>フォルダ直下のファイルのコピーの集計。</summary>
public sealed record DirCopyStat(long DirId, long Files, long Size, long OtherVolume, long SameVolumeOnly, long Pending)
{
    /// <summary>部分ハッシュが分かっていて、どこにもコピーが無いもの（同じサイズのものが無いものを含む）。</summary>
    public long NoCopy => Files - OtherVolume - SameVolumeOnly - Pending;
}

public enum CopyState
{
    /// <summary>同じサイズのものがあるが、部分ハッシュが未計算で比べられない。</summary>
    Pending,
    /// <summary>コピーが無い。</summary>
    None,
    /// <summary>コピーは同じボリュームの中だけ。</summary>
    SameVolume,
    /// <summary>別のボリュームにコピーがある。</summary>
    OtherVolume,
}

/// <summary>ファイル1つと、そのコピーの状況。</summary>
public sealed record FileCopyInfo(FileHit Hit, byte[]? QuickHash, int Copies, CopyState State, string? CopyVolumes)
{
    /// <summary>画面で選んでいるフォルダから見た、ファイルのあるフォルダ（表示用）。</summary>
    public string SubPath { get; init; } = "";

    public string StateText => State switch
    {
        CopyState.Pending => "未計算",
        CopyState.None => "コピー無し",
        CopyState.SameVolume => $"同じボリューム内に {Copies + 1} 個",
        _ => $"{Copies + 1} 個（別ボリュームにも）",
    };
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
    /// <remarks>
    /// scope を指定すると、そのフォルダのファイルと同じサイズのものだけ（比べる相手の外のファイルも含む）。
    /// insideOnly ならフォルダの中どうしで同じサイズのものだけ。
    /// </remarks>
    public IReadOnlyList<HashTarget> PendingQuickHash(IReadOnlyDictionary<long, string> onlineMounts, long minSize = 1,
        DupScope? scope = null, bool insideOnly = false)
    {
        var args = new List<(string, object?)>();
        var where = PendingQuickWhere(minSize, scope, insideOnly, args);
        return Targets(onlineMounts, where, args.ToArray());
    }

    /// <summary>
    /// 範囲の中のファイルだけ（同じサイズのファイルがどこかに他にもあるもの）。範囲の外の相手は読まない。
    /// スキャン直後の計算に使う。
    /// </summary>
    public IReadOnlyList<HashTarget> PendingQuickHashInside(IReadOnlyDictionary<long, string> onlineMounts, DupScope scope, long minSize = 1)
    {
        var args = new List<(string, object?)> { ("$min", Math.Max(1, minSize)) };
        return Targets(onlineMounts, $"""
            f.quick_hash IS NULL AND f.size >= $min AND {ScopeCond("d", scope, args, "$sd")}
            AND f.size IN (SELECT size FROM files WHERE size >= $min GROUP BY size HAVING COUNT(*) > 1)
            """, args.ToArray());
    }

    /// <summary>
    /// 部分ハッシュがまだ無い重複の可能性があるファイルの件数（範囲に関係するもの）。
    /// Online は今つながっていて計算できるもの、Offline はつながっていないボリュームのもの。
    /// </summary>
    public (long Online, long Offline) PendingQuickHashCount(IReadOnlyDictionary<long, string> onlineMounts,
        DupScope? scope = null, bool insideOnly = false, long minSize = 1)
    {
        var args = new List<(string, object?)>();
        var where = PendingQuickWhere(minSize, scope, insideOnly, args);
        using var cmd = _db.Command($"""
            SELECT d.volume_id, COUNT(*) FROM files f JOIN dirs d ON d.id = f.dir_id
            WHERE {where} GROUP BY d.volume_id
            """, args.ToArray());
        using var r = cmd.ExecuteReader();
        long on = 0, off = 0;
        while (r.Read())
            if (onlineMounts.ContainsKey(r.GetInt64(0))) on += r.GetInt64(1); else off += r.GetInt64(1);
        return (on, off);
    }

    private static string PendingQuickWhere(long minSize, DupScope? scope, bool insideOnly, List<(string, object?)> args)
    {
        args.Add(("$min", Math.Max(1, minSize)));
        if (scope == null)
            return """
                f.quick_hash IS NULL AND f.size >= $min
                AND f.size IN (SELECT size FROM files WHERE size >= $min GROUP BY size HAVING COUNT(*) > 1)
                """;
        var inMd = ScopeCond("md", scope, args, "$sc");
        if (insideOnly)
            return $"""
                f.quick_hash IS NULL AND f.size >= $min AND {ScopeCond("d", scope, args, "$sd")}
                AND f.size IN (SELECT m.size FROM files m JOIN dirs md ON md.id = m.dir_id
                               WHERE m.size >= $min AND {inMd} GROUP BY m.size HAVING COUNT(*) > 1)
                """;
        return $"""
            f.quick_hash IS NULL AND f.size >= $min
            AND f.size IN (SELECT size FROM files WHERE size >= $min GROUP BY size HAVING COUNT(*) > 1)
            AND f.size IN (SELECT m.size FROM files m JOIN dirs md ON md.id = m.dir_id WHERE m.size >= $min AND {inMd})
            """;
    }

    // ---- フォルダ別に見る ----

    /// <summary>範囲の中のフォルダすべて（範囲のフォルダ自身を含む）。</summary>
    public IReadOnlyList<ScopeDir> ScopeDirs(DupScope scope)
    {
        var args = new List<(string, object?)>();
        var cond = ScopeCond("d", scope, args, "$sd");
        using var cmd = _db.Command($"SELECT d.id, d.rel_path, d.name FROM dirs d WHERE {cond}", args.ToArray());
        using var r = cmd.ExecuteReader();
        var list = new List<ScopeDir>();
        while (r.Read()) list.Add(new ScopeDir(r.GetInt64(0), r.GetString(1), r.GetString(2)));
        return list;
    }

    /// <summary>
    /// sc（調べるファイル。列 id・size を持つ CTE）に続けて、比べる相手 pool・コピーのまとまり keys・
    /// 部分ハッシュ未計算のものがあって比べきれないサイズ pend の CTE を作る。insideOnly なら相手は範囲の中だけ。
    /// </summary>
    private static string CopyCtes(DupFilter filter, List<(string, object?)> args)
    {
        var inside = filter.InsideOnly && filter.Scope != null ? "AND " + ScopeCond("pd", filter.Scope, args, "$pd") : "";
        return $"""
            pool AS (
              SELECT p.id, p.size, p.quick_hash, pd.volume_id FROM files p JOIN dirs pd ON pd.id = p.dir_id
              WHERE p.size IN (SELECT size FROM sc) {inside}),
            keys AS (
              SELECT size, quick_hash, COUNT(*) AS c, COUNT(DISTINCT volume_id) AS vc FROM pool
              WHERE quick_hash IS NOT NULL GROUP BY size, quick_hash HAVING COUNT(*) > 1),
            pend AS (SELECT size FROM pool GROUP BY size HAVING COUNT(*) > 1 AND COUNT(quick_hash) < COUNT(*))
            """;
    }

    /// <summary>調べるファイルの条件（語・サイズ）。0 バイトは比べないので除く。</summary>
    private static string CopyFileCond(DupFilter filter, List<(string, object?)> args)
    {
        args.Add(("$min", Math.Max(1, filter.MinSize)));
        var cond = "f.size >= $min";
        if (TextCond("f", "d", filter.Text, args, "$t") is { } tc) cond += " AND " + tc;
        return cond;
    }

    /// <summary>範囲の中の各フォルダについて、直下のファイルのコピーの状況を数える（ファイルのあるフォルダだけ）。</summary>
    public IReadOnlyList<DirCopyStat> DirCopyStats(DupFilter filter)
    {
        if (filter.Scope == null) return [];
        var args = new List<(string, object?)>();
        var where = ScopeCond("d", filter.Scope, args, "$sd") + " AND " + CopyFileCond(filter, args);
        using var cmd = _db.Command($"""
            WITH sc AS (SELECT f.id, f.dir_id, f.size, f.quick_hash FROM files f JOIN dirs d ON d.id = f.dir_id WHERE {where}),
            {CopyCtes(filter, args)}
            SELECT sc.dir_id, COUNT(*), SUM(sc.size),
                   SUM(CASE WHEN k.vc > 1 THEN 1 ELSE 0 END),
                   SUM(CASE WHEN k.vc = 1 THEN 1 ELSE 0 END),
                   SUM(CASE WHEN k.c IS NULL AND sc.size IN (SELECT size FROM pend) THEN 1 ELSE 0 END)
            FROM sc LEFT JOIN keys k ON k.size = sc.size AND k.quick_hash = sc.quick_hash
            GROUP BY sc.dir_id
            """, args.ToArray());
        using var r = cmd.ExecuteReader();
        var list = new List<DirCopyStat>();
        while (r.Read())
            list.Add(new DirCopyStat(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)));
        return list;
    }

    /// <summary>
    /// フォルダのファイルと、それぞれのコピーの状況。withSubfolders なら配下のフォルダのファイルも。
    /// コピーを数える相手は filter の範囲・insideOnly に従う。
    /// </summary>
    public IReadOnlyList<FileCopyInfo> DirFileCopies(long volumeId, string relPath, long dirId, bool withSubfolders, DupFilter filter, int limit = 5000)
    {
        var args = new List<(string, object?)> { ("$limit", limit) };
        string dirCond;
        if (withSubfolders) dirCond = ScopeCond("d", new DupScope(volumeId, relPath, ""), args, "$dd");
        else
        {
            dirCond = "f.dir_id = $dir";
            args.Add(("$dir", dirId));
        }
        var where = dirCond + " AND " + CopyFileCond(filter, args);
        using var cmd = _db.Command($"""
            WITH sc AS (SELECT f.id, f.size FROM files f JOIN dirs d ON d.id = f.dir_id WHERE {where}),
            {CopyCtes(filter, args)}
            SELECT {HitColumns}, f.quick_hash, k.c, k.vc,
                   CASE WHEN k.c IS NULL AND f.size IN (SELECT size FROM pend) THEN 1 ELSE 0 END,
                   CASE WHEN k.c IS NULL THEN NULL ELSE (
                     SELECT group_concat(DISTINCT v2.display_name) FROM pool p JOIN volumes v2 ON v2.id = p.volume_id
                     WHERE p.size = f.size AND p.quick_hash = f.quick_hash AND p.id <> f.id) END
            FROM sc JOIN files f ON f.id = sc.id JOIN dirs d ON d.id = f.dir_id JOIN volumes v ON v.id = d.volume_id
            LEFT JOIN keys k ON k.size = f.size AND k.quick_hash = f.quick_hash
            ORDER BY d.rel_path, f.name LIMIT $limit
            """, args.ToArray());
        using var r = cmd.ExecuteReader();
        var list = new List<FileCopyInfo>();
        while (r.Read())
        {
            var hit = new FileHit(r.GetInt64(0), r.GetInt64(1), r.GetString(2), VolumeRepository.ParseKind(r.GetString(3)),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                r.GetString(6), r.GetString(7), r.GetString(8), r.GetInt64(9), r.GetInt64(10), r.GetString(11), r.GetString(12));
            var qh = r.IsDBNull(13) ? null : (byte[])r.GetValue(13);
            var copies = r.IsDBNull(14) ? 0 : r.GetInt32(14) - 1;
            var vc = r.IsDBNull(15) ? 0 : r.GetInt32(15);
            var state = r.GetInt32(16) == 1 ? CopyState.Pending
                : copies == 0 ? CopyState.None
                : vc > 1 ? CopyState.OtherVolume : CopyState.SameVolume;
            var where2 = r.IsDBNull(17) ? null : r.GetString(17).Replace(",", "、");
            list.Add(new FileCopyInfo(hit, qh, copies, state, where2));
        }
        return list;
    }

    // ---- 絞り込み条件の SQL ----

    /// <summary>dirs の別名 d が scope の中（そのフォルダ自身か配下）。</summary>
    private static string ScopeCond(string d, DupScope scope, List<(string, object?)> args, string p)
    {
        args.Add((p + "v", scope.VolumeId));
        if (scope.RelPath.Length == 0) return $"{d}.volume_id = {p}v";
        args.Add((p + "r", scope.RelPath));
        return $"({d}.volume_id = {p}v AND ({d}.rel_path = {p}r OR substr({d}.rel_path, 1, length({p}r) + 1) = {p}r || '\\'))";
    }

    /// <summary>dirs の別名 d が scope を含むフォルダ（scope の親・祖先）。</summary>
    private static string AncestorCond(string d, DupScope scope, List<(string, object?)> args, string p)
    {
        args.Add((p + "v", scope.VolumeId));
        args.Add((p + "r", scope.RelPath));
        return $"({d}.volume_id = {p}v AND ({d}.rel_path = '' OR substr({p}r, 1, length({d}.rel_path) + 1) = {d}.rel_path || '\\'))";
    }

    /// <summary>
    /// 語の条件（空白区切り AND、or で OR）。ファイル名（f が null 以外のとき）かフォルダのパスに含まれれば一致。
    /// 語が無ければ null。
    /// </summary>
    private static string? TextCond(string? f, string d, string? text, List<(string, object?)> args, string p)
    {
        var groups = SearchRepository.ParseQuery(text);
        if (groups.Count == 0) return null;
        var ors = new List<string>();
        int n = 0;
        foreach (var g in groups)
        {
            var ands = new List<string>();
            foreach (var t in g)
            {
                var name = $"{p}{n++}";
                args.Add((name, "%" + SearchRepository.EscapeLike(t) + "%"));
                ands.Add(f == null
                    ? $"{d}.rel_path LIKE {name} ESCAPE '^'"
                    : $"({f}.name LIKE {name} ESCAPE '^' OR {d}.rel_path LIKE {name} ESCAPE '^')");
            }
            ors.Add("(" + string.Join(" AND ", ands) + ")");
        }
        return "(" + string.Join(" OR ", ors) + ")";
    }

    private static string SpreadHaving(int spread, string volumeExpr) => spread switch
    {
        1 => $" AND COUNT(DISTINCT {volumeExpr}) = 1",
        2 => $" AND COUNT(DISTINCT {volumeExpr}) > 1",
        _ => "",
    };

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
        => FileGroups(new DupFilter { Spread = crossVolumeOnly ? 2 : sameVolumeOnly ? 1 : 0 }, limit).Groups;

    /// <summary>
    /// 絞り込んだファイルの重複（無駄な容量の大きい順に limit 件）と、絞り込んだ全体の集計。
    /// 語・範囲の条件は「まとまりのどれか1つが当てはまる」もの。InsideOnly のときは範囲の中のファイルだけで数える。
    /// </summary>
    public FileDupResult FileGroups(DupFilter filter, int limit = 2000)
    {
        var args = new List<(string, object?)> { ("$min", Math.Max(1, filter.MinSize)) };
        var inner = new StringBuilder();
        if (filter.Scope != null && filter.InsideOnly) inner.Append(" AND ").Append(ScopeCond("d", filter.Scope, args, "$sd"));

        var having = new StringBuilder(SpreadHaving(filter.Spread, "d.volume_id"));
        const string confirmed = "(COUNT(f.full_hash) = COUNT(*) AND COUNT(DISTINCT f.full_hash) = 1)";
        having.Append(filter.Status switch
        {
            1 => $" AND {confirmed}",
            2 => $" AND NOT {confirmed} AND COUNT(DISTINCT f.full_hash) <= 1",
            3 => " AND COUNT(DISTINCT f.full_hash) > 1",
            _ => "",
        });

        // まとまりのメンバーの誰かが条件に合う
        var member = new List<string>();
        if (filter.Scope != null) member.Add(ScopeCond("md", filter.Scope, args, "$sm"));
        if (TextCond("m", "md", filter.Text, args, "$t") is { } tc) member.Add(tc);
        var exists = member.Count == 0 ? "" : $"""
            WHERE EXISTS (SELECT 1 FROM files m JOIN dirs md ON md.id = m.dir_id
                          WHERE m.size = g.size AND m.quick_hash = g.qh AND {string.Join(" AND ", member)})
            """;

        using var cmd = _db.Command($"""
            WITH g AS (
              SELECT f.size AS size, f.quick_hash AS qh, MIN(f.name) AS name, COUNT(*) AS cnt, COUNT(DISTINCT d.volume_id) AS vc,
                     COUNT(f.full_hash) AS hashed, COUNT(DISTINCT f.full_hash) AS fd
              FROM files f JOIN dirs d ON d.id = f.dir_id
              WHERE f.quick_hash IS NOT NULL AND f.size >= $min{inner}
              GROUP BY f.size, f.quick_hash
              HAVING COUNT(*) > 1{having})
            SELECT size, qh, name, cnt, vc, hashed, fd FROM g
            {exists}
            ORDER BY size * (cnt - 1) DESC
            """, args.ToArray());
        using var r = cmd.ExecuteReader();
        var list = new List<DuplicateGroup>();
        long total = 0, wasted = 0, sameVol = 0;
        while (r.Read())
        {
            int count = r.GetInt32(3), vols = r.GetInt32(4), hashed = r.GetInt32(5), distinct = r.GetInt32(6);
            var g = new DuplicateGroup(r.GetInt64(0), (byte[])r[1], r.GetString(2), count, vols, hashed,
                Confirmed: hashed == count && distinct == 1, Mixed: distinct > 1);
            total++;
            wasted += g.Wasted;
            if (vols == 1) sameVol += g.Wasted;
            if (list.Count < limit) list.Add(g);
        }
        return new FileDupResult(list, total, wasted, sameVol);
    }

    /// <summary>まとまりに入っているファイル。insideOnly なら範囲の中のものだけ。範囲の中のものを先に並べる。</summary>
    public IReadOnlyList<FileHit> GroupMembers(long size, byte[] quickHash, DupScope? scope = null, bool insideOnly = false)
    {
        var args = new List<(string, object?)> { ("$size", size), ("$qh", quickHash) };
        var where = "f.size = $size AND f.quick_hash = $qh";
        var order = "v.display_name, d.rel_path, f.name";
        if (scope != null)
        {
            var sc = ScopeCond("d", scope, args, "$sd");
            if (insideOnly) where += " AND " + sc;
            else order = $"CASE WHEN {sc} THEN 0 ELSE 1 END, " + order;
        }
        using var cmd = _db.Command($"""
            SELECT {HitColumns}
            FROM files f JOIN dirs d ON d.id = f.dir_id JOIN volumes v ON v.id = d.volume_id
            WHERE {where}
            ORDER BY {order}
            """, args.ToArray());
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
    public IReadOnlyList<FolderGroup> FolderGroups(int limit = 1000) => FolderGroups(DupFilter.None, limit);

    /// <summary>
    /// 絞り込んだフォルダの重複。範囲を指定すると、範囲の中か、範囲を含むフォルダ（丸ごとコピーの外側）のまとまり。
    /// InsideOnly のときは範囲の中のフォルダどうしだけ。語はメンバーのどれかのパスに含まれるもの。
    /// </summary>
    public IReadOnlyList<FolderGroup> FolderGroups(DupFilter filter, int limit = 1000)
    {
        var groups = new List<FolderGroup>();
        var dupSigs = new HashSet<string>();
        var args = new List<(string, object?)> { ("$min", filter.MinSize) };
        var inside = filter.Scope != null && filter.InsideOnly ? " AND " + ScopeCond("d", filter.Scope, args, "$sd") : "";
        using (var cmd = _db.Command($"""
            SELECT signature, MIN(name), COUNT(*), MAX(total_size), MAX(file_count), COUNT(DISTINCT volume_id)
            FROM dirs d WHERE signature IS NOT NULL AND file_count > 0 AND total_size >= $min{inside}
            GROUP BY signature HAVING COUNT(*) > 1{SpreadHaving(filter.Spread, "volume_id")}
            """, args.ToArray()))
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

        IEnumerable<FolderGroup> result = groups.Where(g => !inner.Contains(Convert.ToHexString(g.Signature)));

        // メンバーの誰かが範囲・語に合うまとまりだけ
        var member = new List<string>();
        var margs = new List<(string, object?)>();
        if (filter.Scope != null && !filter.InsideOnly)
            member.Add(filter.Scope.RelPath.Length == 0
                ? ScopeCond("d", filter.Scope, margs, "$sm")
                : $"({ScopeCond("d", filter.Scope, margs, "$sm")} OR {AncestorCond("d", filter.Scope, margs, "$sa")})");
        if (TextCond(null, "d", filter.Text, margs, "$t") is { } tc) member.Add(tc);
        if (member.Count > 0)
        {
            var hit = new HashSet<string>();
            using var cmd = _db.Command($"""
                SELECT DISTINCT signature FROM dirs d
                WHERE signature IS NOT NULL AND file_count > 0 AND {string.Join(" AND ", member)}
                """, margs.ToArray());
            using var r = cmd.ExecuteReader();
            while (r.Read()) hit.Add(Convert.ToHexString((byte[])r[0]));
            result = result.Where(g => hit.Contains(Convert.ToHexString(g.Signature)));
        }
        return result.OrderByDescending(g => g.Wasted).Take(limit).ToList();
    }

    /// <summary>まとまりに入っているフォルダ。insideOnly なら範囲の中のものだけ。</summary>
    public IReadOnlyList<FolderHit> FolderMembers(byte[] signature, DupScope? scope = null, bool insideOnly = false)
    {
        var args = new List<(string, object?)> { ("$s", signature) };
        var inside = scope != null && insideOnly ? " AND " + ScopeCond("d", scope, args, "$sd") : "";
        using var cmd = _db.Command($"""
            SELECT d.id, v.id, v.display_name, v.last_mount, d.rel_path, d.total_size, d.file_count
            FROM dirs d JOIN volumes v ON v.id = d.volume_id
            WHERE d.signature = $s AND d.file_count > 0{inside}
            ORDER BY v.display_name, d.rel_path
            """, args.ToArray());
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

    /// <summary>バックアップ無しの一覧の条件（範囲・語・サイズ）。範囲は常にその中のファイルだけ。</summary>
    private static string UniqueFilterCond(DupFilter filter, List<(string, object?)> args)
    {
        var parts = new List<string>();
        if (filter.Scope != null) parts.Add(ScopeCond("d", filter.Scope, args, "$sd"));
        if (TextCond("f", "d", filter.Text, args, "$t") is { } tc) parts.Add(tc);
        if (filter.MinSize > 0)
        {
            parts.Add("f.size >= $min");
            args.Add(("$min", filter.MinSize));
        }
        return parts.Count == 0 ? "1 = 1" : string.Join(" AND ", parts);
    }

    public IReadOnlyList<UniqueSummary> UniqueSummaries(DupFilter? filter = null)
    {
        var args = new List<(string, object?)>();
        var where = UniqueFilterCond(filter ?? DupFilter.None, args);
        using var cmd = _db.Command($"""
            SELECT v.id, v.display_name,
                   SUM(CASE WHEN {UniqueCondition} THEN 1 ELSE 0 END),
                   SUM(CASE WHEN {UniqueCondition} THEN f.size ELSE 0 END),
                   COUNT(*), SUM(f.size)
            FROM files f JOIN dirs d ON d.id = f.dir_id JOIN volumes v ON v.id = d.volume_id
            WHERE {where}
            GROUP BY v.id ORDER BY v.display_name
            """, args.ToArray());
        using var r = cmd.ExecuteReader();
        var list = new List<UniqueSummary>();
        while (r.Read())
            list.Add(new UniqueSummary(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)));
        return list;
    }

    public IReadOnlyList<FileHit> UniqueFiles(long volumeId, int limit = 5000) => UniqueFiles(volumeId, DupFilter.None, limit);

    public IReadOnlyList<FileHit> UniqueFiles(long volumeId, DupFilter filter, int limit = 5000)
    {
        var args = new List<(string, object?)> { ("$v", volumeId), ("$limit", limit) };
        var where = UniqueFilterCond(filter, args);
        using var cmd = _db.Command($"""
            SELECT {HitColumns}
            FROM files f JOIN dirs d ON d.id = f.dir_id JOIN volumes v ON v.id = d.volume_id
            WHERE d.volume_id = $v AND {where} AND {UniqueCondition}
            ORDER BY f.size DESC LIMIT $limit
            """, args.ToArray());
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
