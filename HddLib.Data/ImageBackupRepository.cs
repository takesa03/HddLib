using System.Globalization;

namespace HddLib.Data;

/// <summary>
/// Windows のイメージバックアップ（WindowsImageBackup\&lt;PC名&gt;\Backup yyyy-MM-dd HHmmss）1回分。
/// Readable が false のものは、アクセス拒否で中を読めなかった PC のフォルダ（回数や日時は分からない）。
/// </summary>
public sealed record ImageBackup(
    long VolumeId, string VolumeName, string? LastMount, string? LocationNote,
    string Pc, DateTime? CreatedUtc, string RelPath, long Size, long FileCount, bool Readable)
{
    public string FullPath => LastMount is { } m ? Path.Combine(m, RelPath) : RelPath;
    public DateTime? CreatedLocal => CreatedUtc?.ToLocalTime();
    public string State => Readable ? "" : "中を読めません（アクセス拒否）";
}

public sealed class ImageBackupRepository
{
    private const string Folder = "WindowsImageBackup";
    private readonly CatalogDb _db;

    public ImageBackupRepository(CatalogDb db) => _db = db;

    /// <summary>フォルダ名「Backup 2025-12-31 082645」の日時（UTC で付けられている）。形が違えば null。</summary>
    public static DateTime? ParseSetName(string name) =>
        name.StartsWith("Backup ", StringComparison.OrdinalIgnoreCase) &&
        DateTime.TryParseExact(name[7..], "yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)
            ? t : null;

    /// <summary>カタログにあるイメージバックアップすべて（PC 名・新しい順）。</summary>
    public IReadOnlyList<ImageBackup> All()
    {
        var list = new List<ImageBackup>();
        using (var cmd = _db.Command($"""
            SELECT v.id, v.display_name, v.last_mount, v.location_note, p.name, d.name, d.rel_path, d.total_size, d.file_count
            FROM dirs d JOIN dirs p ON p.id = d.parent_id JOIN dirs g ON g.id = p.parent_id JOIN volumes v ON v.id = d.volume_id
            WHERE g.name = '{Folder}' COLLATE NOCASE AND d.name LIKE 'Backup %'
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                if (ParseSetName(r.GetString(5)) is not { } created) continue;
                list.Add(new ImageBackup(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.GetString(4), created, r.GetString(6), r.GetInt64(7), r.GetInt64(8), true));
            }
        }

        // PC のフォルダごと読めなかったもの（その下の Logs などだけ読めなかったものは数えない）
        using (var cmd = _db.Command($"""
            SELECT v.id, v.display_name, v.last_mount, v.location_note, e.rel_path
            FROM scan_errors e JOIN volumes v ON v.id = e.volume_id
            WHERE e.rel_path LIKE '%{Folder}%'
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var rel = r.GetString(4);
                var parts = rel.Split('\\');
                var i = Array.FindIndex(parts, s => s.Equals(Folder, StringComparison.OrdinalIgnoreCase));
                if (i < 0 || parts.Length != i + 2) continue;
                list.Add(new ImageBackup(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    parts[i + 1], null, rel, 0, 0, false));
            }
        }

        return list
            .OrderBy(b => b.Pc, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(b => b.CreatedUtc ?? DateTime.MaxValue)
            .ToList();
    }
}
