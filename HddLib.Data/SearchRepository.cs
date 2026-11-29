using System.Text;
using HddLib.Core.Volumes;
using Microsoft.Data.Sqlite;

namespace HddLib.Data;

public sealed record FileHit(
    long FileId, long VolumeId, string VolumeName, MediaKind VolumeKind, string? LastMount, string? LocationNote,
    string DirRel, string Name, string Ext, long Size, long Mtime, string FirstSeenAt, string LastSeenAt)
{
    /// <summary>最後に見つけた場所でのフルパス（ドライブレターは変わっている可能性がある）。</summary>
    public string FullPath
    {
        get
        {
            var root = LastMount ?? "";
            var rel = DirRel.Length == 0 ? Name : DirRel + "\\" + Name;
            return root.Length == 0 ? rel : Path.Combine(root, rel);
        }
    }

    public DateTime MtimeUtc => DateTime.FromFileTimeUtc(Mtime);
}

/// <summary>ファイル検索の条件。</summary>
public sealed record FileQuery
{
    public string? Text { get; init; }
    public long? VolumeId { get; init; }
    /// <summary>このフォルダの配下だけ（<see cref="VolumeId"/> と一緒に使う）。</summary>
    public string? UnderRelPath { get; init; }
    /// <summary>拡張子（ドットなし・小文字）。</summary>
    public IReadOnlyList<string>? Extensions { get; init; }
    public long? MinSize { get; init; }
    public long? MaxSize { get; init; }
    public DateTime? ModifiedAfterUtc { get; init; }
    public DateTime? ModifiedBeforeUtc { get; init; }
    /// <summary>最終確認日がこれより前（長く調べていないもの）。</summary>
    public DateTime? LastSeenBeforeUtc { get; init; }
    public bool OrderBySizeDesc { get; init; }
    public int Limit { get; init; } = 1000;
}

public sealed record ScanErrorRow(string VolumeName, string? LastMount, string RelPath, string Message, string At)
{
    public string FullPath => LastMount is { } m ? Path.Combine(m, RelPath) : RelPath;
}

public sealed record DirNode(long Id, long VolumeId, long? ParentId, string Name, string RelPath, long TotalSize, long FileCount, string? LastScannedAt);

/// <summary>名前検索とフォルダの読み出し。</summary>
public sealed class SearchRepository
{
    private readonly CatalogDb _db;

    public SearchRepository(CatalogDb db) => _db = db;

    /// <summary>
    /// ファイル名の部分一致検索。空白で区切った語をすべて含むものを探す（大文字小文字は区別しない）。
    /// 3文字以上の語は全文検索（trigram）で、1〜2文字の語は LIKE で絞る。
    /// </summary>
    public IReadOnlyList<FileHit> SearchFiles(string text, int limit = 1000, long? volumeId = null)
        => Find(new FileQuery { Text = text, VolumeId = volumeId, Limit = limit });

    /// <summary>条件に合うファイルを探す。名前・範囲・種類・サイズ・日付で絞り込む（条件が無いものは無視）。</summary>
    public IReadOnlyList<FileHit> Find(FileQuery q)
    {
        var groups = ParseQuery(q.Text);

        var sql = new StringBuilder("""
            SELECT f.id, v.id, v.display_name, v.media_kind, v.last_mount, v.location_note,
                   d.rel_path, f.name, f.ext, f.size, f.mtime, f.first_seen_at, f.last_seen_at
            FROM files f
            JOIN dirs d ON d.id = f.dir_id
            JOIN volumes v ON v.id = d.volume_id
            """);
        var args = new List<(string, object?)>();
        var where = new List<string> { "1 = 1" };

        // 語のまとまり（AND）を OR でつなぐ: (a AND b) OR (c)
        var orParts = new List<string>();
        int n = 0;
        foreach (var group in groups)
        {
            var andParts = new List<string>();
            var longTerms = group.Where(t => t.Length >= 3).ToList();
            if (longTerms.Count > 0)
            {
                var name = $"$m{n++}";
                andParts.Add($"f.id IN (SELECT rowid FROM files_fts WHERE files_fts MATCH {name})");
                args.Add((name, string.Join(" AND ", longTerms.Select(t => "\"" + t.Replace("\"", "\"\"") + "\""))));
            }
            foreach (var t in group.Where(t => t.Length < 3))
            {
                var name = $"$s{n++}";
                andParts.Add($"f.name LIKE {name} ESCAPE '^'");
                args.Add((name, "%" + EscapeLike(t) + "%"));
            }
            orParts.Add("(" + string.Join(" AND ", andParts) + ")");
        }
        if (orParts.Count > 0) where.Add("(" + string.Join(" OR ", orParts) + ")");
        if (q.VolumeId != null)
        {
            where.Add("v.id = $vol");
            args.Add(("$vol", q.VolumeId));
            if (!string.IsNullOrEmpty(q.UnderRelPath))
            {
                where.Add("(d.rel_path = $under OR substr(d.rel_path, 1, length($under) + 1) = $under || '\\')");
                args.Add(("$under", q.UnderRelPath));
            }
        }
        if (q.Extensions is { Count: > 0 })
        {
            var names = q.Extensions.Select((e, i) => $"$e{i}").ToList();
            where.Add($"f.ext IN ({string.Join(", ", names)})");
            for (int i = 0; i < names.Count; i++) args.Add((names[i], q.Extensions[i]));
        }
        if (q.MinSize != null) { where.Add("f.size >= $minSize"); args.Add(("$minSize", q.MinSize)); }
        if (q.MaxSize != null) { where.Add("f.size <= $maxSize"); args.Add(("$maxSize", q.MaxSize)); }
        if (q.ModifiedAfterUtc != null) { where.Add("f.mtime >= $mAfter"); args.Add(("$mAfter", q.ModifiedAfterUtc.Value.ToFileTimeUtc())); }
        if (q.ModifiedBeforeUtc != null) { where.Add("f.mtime < $mBefore"); args.Add(("$mBefore", q.ModifiedBeforeUtc.Value.ToFileTimeUtc())); }
        if (q.LastSeenBeforeUtc != null)
        {
            where.Add("f.last_seen_at < $seen");
            args.Add(("$seen", q.LastSeenBeforeUtc.Value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)));
        }

        sql.Append(" WHERE ").Append(string.Join(" AND ", where));
        sql.Append(q.OrderBySizeDesc ? " ORDER BY f.size DESC" : " ORDER BY f.name COLLATE NOCASE");
        sql.Append(" LIMIT $limit");
        args.Add(("$limit", q.Limit));

        using var cmd = _db.Command(sql.ToString(), args.ToArray());
        using var r = cmd.ExecuteReader();
        var list = new List<FileHit>();
        while (r.Read()) list.Add(ReadHit(r));
        return list;
    }

    /// <summary>
    /// 検索語を「AND でつなぐ語のまとまり」の OR に分ける。
    /// 空白区切りは AND（「and」「&amp;」と書いてもよい）、「or」「|」で区切ると OR。大文字小文字は問わない。
    /// 例: 「M42 fits or M31 jpg」→ (M42 AND fits) OR (M31 AND jpg)
    /// </summary>
    public static List<List<string>> ParseQuery(string? text)
    {
        var groups = new List<List<string>> { new() };
        var tokens = (text ?? "").Replace("|", " | ").Replace("｜", " | ").Replace("　", " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var t in tokens)
        {
            if (t == "|" || t.Equals("or", StringComparison.OrdinalIgnoreCase))
            {
                if (groups[^1].Count > 0) groups.Add(new List<string>());
            }
            else if (t == "&" || t.Equals("and", StringComparison.OrdinalIgnoreCase))
                continue;
            else
                groups[^1].Add(t);
        }
        return groups.Where(g => g.Count > 0).ToList();
    }

    /// <summary>同じ名前・同じサイズのファイル（中身が同じ可能性が高い。ハッシュでの確認は Phase 4）。</summary>
    public IReadOnlyList<FileHit> SameNameAndSize(long fileId)
    {
        using var cmd = _db.Command("""
            SELECT f.id, v.id, v.display_name, v.media_kind, v.last_mount, v.location_note,
                   d.rel_path, f.name, f.ext, f.size, f.mtime, f.first_seen_at, f.last_seen_at
            FROM files o
            JOIN files f ON f.size = o.size AND f.name = o.name COLLATE NOCASE AND f.id <> o.id
            JOIN dirs d ON d.id = f.dir_id JOIN volumes v ON v.id = d.volume_id
            WHERE o.id = $id
            ORDER BY v.display_name, d.rel_path
            LIMIT 200
            """, ("$id", fileId));
        using var r = cmd.ExecuteReader();
        var list = new List<FileHit>();
        while (r.Read()) list.Add(ReadHit(r));
        return list;
    }

    /// <summary>相対パスでフォルダを探す。</summary>
    public DirNode? DirByRel(long volumeId, string relPath)
    {
        using var cmd = _db.Command("SELECT id, volume_id, parent_id, name, rel_path, total_size, file_count, last_scanned_at FROM dirs WHERE volume_id = $v AND rel_path = $r",
            ("$v", volumeId), ("$r", relPath));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new DirNode(r.GetInt64(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.GetString(3), r.GetString(4),
            r.GetInt64(5), r.GetInt64(6), r.IsDBNull(7) ? null : r.GetString(7)) : null;
    }

    /// <summary>ボリュームのルートフォルダ。</summary>
    public DirNode? RootDir(long volumeId) => Dirs("WHERE volume_id = $p AND rel_path = ''", volumeId).FirstOrDefault();

    /// <summary>子フォルダ（名前順）。</summary>
    public IReadOnlyList<DirNode> ChildDirs(long dirId) => Dirs("WHERE parent_id = $p", dirId);

    /// <summary>フォルダ直下のファイル。</summary>
    public IReadOnlyList<FileHit> FilesIn(long dirId)
    {
        using var cmd = _db.Command("""
            SELECT f.id, v.id, v.display_name, v.media_kind, v.last_mount, v.location_note,
                   d.rel_path, f.name, f.ext, f.size, f.mtime, f.first_seen_at, f.last_seen_at
            FROM files f JOIN dirs d ON d.id = f.dir_id JOIN volumes v ON v.id = d.volume_id
            WHERE f.dir_id = $d ORDER BY f.name
            """, ("$d", dirId));
        using var r = cmd.ExecuteReader();
        var list = new List<FileHit>();
        while (r.Read()) list.Add(ReadHit(r));
        return list;
    }

    /// <summary>管理対象外の拡張子の集計（件数の多い順）。</summary>
    public IReadOnlyList<(string Ext, long Count, long Size)> OtherExtensions(long? volumeId = null, int limit = 50)
    {
        using var cmd = _db.Command($"""
            SELECT ext, SUM(file_count) c, SUM(total_size) s FROM ext_stats
            {(volumeId != null ? "WHERE volume_id = $v" : "")}
            GROUP BY ext ORDER BY s DESC LIMIT $limit
            """, ("$v", volumeId), ("$limit", limit));
        using var r = cmd.ExecuteReader();
        var list = new List<(string, long, long)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetInt64(1), r.GetInt64(2)));
        return list;
    }

    /// <summary>直近のスキャンで飛ばしたフォルダ。</summary>
    public IReadOnlyList<ScanErrorRow> ScanErrors(long? volumeId = null)
    {
        using var cmd = _db.Command($"""
            SELECT v.display_name, v.last_mount, e.rel_path, e.message, e.at
            FROM scan_errors e JOIN volumes v ON v.id = e.volume_id
            {(volumeId != null ? "WHERE v.id = $v" : "")}
            ORDER BY v.display_name, e.rel_path
            """, ("$v", volumeId));
        using var r = cmd.ExecuteReader();
        var list = new List<ScanErrorRow>();
        while (r.Read())
            list.Add(new ScanErrorRow(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        return list;
    }

    private IReadOnlyList<DirNode> Dirs(string where, long p)
    {
        using var cmd = _db.Command($"""
            SELECT id, volume_id, parent_id, name, rel_path, total_size, file_count, last_scanned_at FROM dirs {where} ORDER BY name COLLATE NOCASE
            """, ("$p", p));
        using var r = cmd.ExecuteReader();
        var list = new List<DirNode>();
        while (r.Read())
            list.Add(new DirNode(r.GetInt64(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.GetString(3), r.GetString(4),
                r.GetInt64(5), r.GetInt64(6), r.IsDBNull(7) ? null : r.GetString(7)));
        return list;
    }

    private static FileHit ReadHit(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetInt64(1), r.GetString(2), VolumeRepository.ParseKind(r.GetString(3)),
        r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
        r.GetString(6), r.GetString(7), r.GetString(8), r.GetInt64(9), r.GetInt64(10), r.GetString(11), r.GetString(12));

    internal static string EscapeLike(string s) => s.Replace("^", "^^").Replace("%", "^%").Replace("_", "^_");
}
