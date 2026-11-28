namespace HddLib.Data;

public sealed record VolumeStat(long VolumeId, string Name, string? HostName, long? Capacity, long? Free, long CatalogSize, long FileCount, string? LastScannedAt)
{
    /// <summary>ドライブの使用率（容量が分かるとき）。</summary>
    public double UsedRatio => Capacity is long c && c > 0 && Free is long f ? (double)(c - f) / c : 0;
    /// <summary>管理対象のファイルが占める割合。</summary>
    public double CatalogRatio => Capacity is long c && c > 0 ? (double)CatalogSize / c : 0;
}

public sealed record ExtStat(string Ext, long Count, long Size);

public sealed record FolderStat(long VolumeId, string VolumeName, string RelPath, long TotalSize, long FileCount);

/// <summary>統計（ボリューム別・種類別・大きいフォルダ）。</summary>
public sealed class StatsRepository
{
    private readonly CatalogDb _db;

    public StatsRepository(CatalogDb db) => _db = db;

    public IReadOnlyList<VolumeStat> Volumes()
    {
        using var cmd = _db.Command("""
            SELECT v.id, v.display_name, h.name, v.total_bytes, v.free_bytes,
                   COALESCE(d.total_size, 0), COALESCE(d.file_count, 0), v.last_scanned_at
            FROM volumes v LEFT JOIN hosts h ON h.id = v.host_id
            LEFT JOIN dirs d ON d.volume_id = v.id AND d.rel_path = ''
            ORDER BY COALESCE(d.total_size, 0) DESC
            """);
        using var r = cmd.ExecuteReader();
        var list = new List<VolumeStat>();
        while (r.Read())
            list.Add(new VolumeStat(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.IsDBNull(3) ? null : r.GetInt64(3), r.IsDBNull(4) ? null : r.GetInt64(4), r.GetInt64(5), r.GetInt64(6),
                r.IsDBNull(7) ? null : r.GetString(7)));
        return list;
    }

    public IReadOnlyList<ExtStat> Extensions(long? volumeId = null)
    {
        using var cmd = _db.Command($"""
            SELECT f.ext, COUNT(*), SUM(f.size) FROM files f
            {(volumeId != null ? "JOIN dirs d ON d.id = f.dir_id WHERE d.volume_id = $v" : "")}
            GROUP BY f.ext ORDER BY SUM(f.size) DESC
            """, ("$v", volumeId));
        using var r = cmd.ExecuteReader();
        var list = new List<ExtStat>();
        while (r.Read()) list.Add(new ExtStat(r.GetString(0), r.GetInt64(1), r.GetInt64(2)));
        return list;
    }

    /// <summary>大きいフォルダ（ボリューム直下から2階層目まで）。</summary>
    public IReadOnlyList<FolderStat> LargestFolders(int limit = 50, long? volumeId = null)
    {
        using var cmd = _db.Command($"""
            SELECT d.volume_id, v.display_name, d.rel_path, d.total_size, d.file_count
            FROM dirs d JOIN volumes v ON v.id = d.volume_id
            WHERE d.rel_path <> '' AND (length(d.rel_path) - length(replace(d.rel_path, '\', ''))) <= 1
              {(volumeId != null ? "AND d.volume_id = $v" : "")}
            ORDER BY d.total_size DESC LIMIT $limit
            """, ("$v", volumeId), ("$limit", limit));
        using var r = cmd.ExecuteReader();
        var list = new List<FolderStat>();
        while (r.Read()) list.Add(new FolderStat(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4)));
        return list;
    }
}
