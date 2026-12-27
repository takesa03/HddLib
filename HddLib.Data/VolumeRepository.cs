using HddLib.Core.Volumes;
using Microsoft.Data.Sqlite;

namespace HddLib.Data;

public sealed record VolumeRecord
{
    public long Id { get; init; }
    public required string Uid { get; init; }
    public IdMethod IdMethod { get; init; }
    public string? Label { get; init; }
    public string? FileSystem { get; init; }
    public uint? Serial { get; init; }
    public long? TotalBytes { get; init; }
    public long? FreeBytes { get; init; }
    public MediaKind Kind { get; init; }
    public string? DiskModel { get; init; }
    public required string DisplayName { get; init; }
    public string? LocationNote { get; init; }
    public long? HostId { get; init; }
    public string? HostName { get; init; }
    public string? LastMount { get; init; }
    public string RegisteredAt { get; init; } = "";
    public string? LastScannedAt { get; init; }
    public string? LastScanSource { get; init; }
    public IReadOnlyList<string> DisabledPresets { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ExtraRules { get; init; } = Array.Empty<string>();
}

public sealed record MountRefresh(int Changed, IReadOnlyList<VolumeProbe> Unregistered);

public sealed record ScanRootRecord(long Id, long VolumeId, string RelPath, bool Enabled, string? LastScannedAt);

/// <summary>ボリュームの特定・登録の結果。</summary>
public sealed record VolumeMatch(VolumeRecord Volume, bool IsNew, string? Warning);

/// <summary>ボリューム・ホスト・スキャン対象フォルダの読み書き。</summary>
public sealed class VolumeRepository
{
    private readonly CatalogDb _db;

    public VolumeRepository(CatalogDb db) => _db = db;

    /// <summary>
    /// 接続中のボリュームに当たる登録を探し、無ければ登録する。
    /// ID ファイルがあればその UUID で、無ければ指紋（シリアル等）か UNC で探す。
    /// <paramref name="writeIdFile"/> が true なら、ID ファイルが無いボリュームに書き込んで ID ファイル方式にする（書けなければ指紋方式のまま）。
    /// </summary>
    public VolumeMatch FindOrRegister(VolumeProbe probe, bool writeIdFile, string? displayName = null)
    {
        string? warning = null;
        VolumeRecord? found = null;

        if (probe.IdFileUid != null)
        {
            found = FindByUid(probe.IdFileUid);
            if (found != null && LooksDifferent(found, probe))
                warning = $"ID ファイルは「{found.DisplayName}」のものですが、シリアル番号・容量が登録時と違います。ドライブを丸ごとコピーした別のドライブかもしれません。";
        }
        else
        {
            found = FindByFallback(probe, out _);
            if (found != null && writeIdFile)
            {
                // 以前は書けなかった場所に書けるようになったら ID ファイル方式へ移す
                var uid = IdFile.NewUid();
                if (IdFile.TryWrite(probe.RootPath, new IdFile { Uid = uid, Created = CatalogDb.Now(), Name = found.DisplayName }, out _))
                {
                    _db.Exec("UPDATE volumes SET uid = $uid, id_method = 'idfile' WHERE id = $id", ("$uid", uid), ("$id", found.Id));
                    found = FindByUid(uid);
                }
            }
        }

        var hostId = probe.HostName != null ? EnsureHost(probe.HostName, probe.Kind == MediaKind.Network) : (long?)null;

        if (found != null)
        {
            _db.Exec("""
                UPDATE volumes SET label = $label, fs_type = $fs, serial = $serial, total_bytes = $total, free_bytes = $free,
                       media_kind = $kind, disk_model = COALESCE($model, disk_model), host_id = $host, last_mount = $mount
                WHERE id = $id
                """,
                ("$label", probe.Label), ("$fs", probe.FileSystem), ("$serial", (long?)probe.Serial), ("$total", probe.TotalBytes),
                ("$free", probe.FreeBytes), ("$kind", KindText(probe.Kind)), ("$model", probe.DiskModel), ("$host", hostId),
                ("$mount", probe.RootPath), ("$id", found.Id));
            return new VolumeMatch(Get(found.Id)!, false, warning);
        }

        // 新規登録
        var name = displayName ?? DefaultDisplayName(probe);
        string newUid;
        IdMethod method;
        if (probe.IdFileUid != null)
        {
            newUid = probe.IdFileUid;   // 他の PC のカタログで登録済みのドライブ
            method = IdMethod.IdFile;
        }
        else if (writeIdFile && IdFile.TryWrite(probe.RootPath, new IdFile { Uid = newUid = IdFile.NewUid(), Created = CatalogDb.Now(), Name = name }, out _))
        {
            method = IdMethod.IdFile;
        }
        else
        {
            newUid = probe.FallbackUid;
            method = probe.FallbackMethod;
        }

        var id = (long)_db.Scalar("""
            INSERT INTO volumes(uid, id_method, label, fs_type, serial, total_bytes, free_bytes, media_kind, disk_model,
                                display_name, host_id, last_mount, registered_at)
            VALUES ($uid, $method, $label, $fs, $serial, $total, $free, $kind, $model, $name, $host, $mount, $now)
            RETURNING id
            """,
            ("$uid", newUid), ("$method", MethodText(method)), ("$label", probe.Label), ("$fs", probe.FileSystem),
            ("$serial", (long?)probe.Serial), ("$total", probe.TotalBytes), ("$free", probe.FreeBytes), ("$kind", KindText(probe.Kind)),
            ("$model", probe.DiskModel), ("$name", name), ("$host", hostId), ("$mount", probe.RootPath), ("$now", CatalogDb.Now()))!;

        // 既定のスキャン対象: Windows のドライブはユーザーフォルダ、それ以外はドライブ全体
        var defaultRoot = probe.IsSystemDrive ? DefaultUserRoot(probe.RootPath) : "";
        AddRoot(id, defaultRoot);

        return new VolumeMatch(Get(id)!, true, warning);
    }

    private static string DefaultUserRoot(string volumeRoot)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return profile.StartsWith(volumeRoot, StringComparison.OrdinalIgnoreCase) ? profile[volumeRoot.Length..].Trim('\\') : "";
    }

    private static bool LooksDifferent(VolumeRecord v, VolumeProbe p)
        => p.Kind != MediaKind.Network && v.Serial != null && p.Serial != null &&
           (v.Serial != p.Serial || (v.TotalBytes != null && p.TotalBytes != null && v.TotalBytes != p.TotalBytes));

    /// <summary>
    /// ID ファイルの無いボリュームの登録を探す。
    /// 指紋には容量が入っているが、Windows の更新（回復パーティションの作り直し）などで容量は変わり得る。
    /// そのため、完全に一致するものが無くても、シリアル番号・ファイルシステム・ディスクの型番・PC が同じなら同じボリュームとみなし、登録を今の容量に直す。
    /// 以前の版で容量違いの二重登録ができていれば、1つにまとめる。
    /// </summary>
    /// <param name="fixedUp">登録を直した・まとめたなら true</param>
    private VolumeRecord? FindByFallback(VolumeProbe probe, out bool fixedUp)
    {
        fixedUp = false;
        var exact = FindByUid(probe.FallbackUid);
        if (probe.Kind == MediaKind.Network || probe.Serial is null or 0) return exact;

        var same = Query("WHERE v.id_method = 'fingerprint' AND v.serial = $p", (long)probe.Serial.Value)
            .Where(v => v.Id == exact?.Id || IsResized(v, probe))
            .OrderBy(v => v.Id).ToList();
        if (same.Count == 0) return exact;

        var found = exact ?? (same.Count == 1 ? same[0] : null);
        if (same.Count == 2 && MergeResized(same[0], same[1]))
        {
            found = Get(same[0].Id)!;
            fixedUp = true;
        }
        if (found == null || (found.Uid == probe.FallbackUid && !fixedUp)) return found;

        // 表示名が付けたときのまま（末尾が前の容量）なら、容量の部分だけ直す
        var name = found.DisplayName;
        foreach (var old in same)
            if (old.TotalBytes is long o && probe.TotalBytes is long t && name.EndsWith(" " + FormatSize(o), StringComparison.Ordinal))
            {
                name = name[..^FormatSize(o).Length] + FormatSize(t);
                break;
            }
        _db.Exec("UPDATE volumes SET uid = $uid, total_bytes = $total, free_bytes = $free, display_name = $name WHERE id = $id",
            ("$uid", probe.FallbackUid), ("$total", probe.TotalBytes), ("$free", probe.FreeBytes), ("$name", name), ("$id", found.Id));
        fixedUp = true;
        return Get(found.Id);
    }

    /// <summary>容量だけが変わった同じボリュームか。丸ごとコピーした別のドライブ（両方つながっている・型番や PC が違う）は除く。</summary>
    private static bool IsResized(VolumeRecord v, VolumeProbe p)
        => string.Equals(v.FileSystem, p.FileSystem, StringComparison.OrdinalIgnoreCase)
           && v.DiskModel == p.DiskModel
           && string.Equals(v.HostName, p.HostName, StringComparison.OrdinalIgnoreCase)
           && (string.Equals(v.LastMount, p.RootPath, StringComparison.OrdinalIgnoreCase) || !IsOnline(v));

    /// <summary>
    /// 二重登録された同じボリュームを、先に登録したほう（名前・保管場所・除外の設定）に、後から調べたほうの中身を移してまとめる。
    /// 変わっていないファイルのハッシュと、初回確認日は引き継ぐ。
    /// スキャン対象が違うなど、移すと記録が失われる場合は何もしない（false）。
    /// </summary>
    private bool MergeResized(VolumeRecord keep, VolumeRecord newer)
    {
        var a = Roots(keep.Id);
        var b = Roots(newer.Id);
        bool covered = a.Count == b.Count && a.All(x => b.Any(y =>
            string.Equals(x.RelPath, y.RelPath, StringComparison.OrdinalIgnoreCase) && y.LastScannedAt != null &&
            (x.LastScannedAt == null || string.CompareOrdinal(y.LastScannedAt, x.LastScannedAt) >= 0)));
        if (!covered) return false;

        using var tx = _db.Connection.BeginTransaction();
        void Exec(string sql)
        {
            using var c = _db.Command(sql, ("$keep", keep.Id), ("$new", newer.Id));
            c.Transaction = tx;
            c.ExecuteNonQuery();
        }
        Exec("DROP TABLE IF EXISTS temp.merge_old");
        Exec("""
            CREATE TEMP TABLE merge_old AS
            SELECT n.id AS id, o.first_seen_at,
                   CASE WHEN o.size = n.size AND abs(o.mtime - n.mtime) <= TOL THEN o.quick_hash END AS quick_hash,
                   CASE WHEN o.size = n.size AND abs(o.mtime - n.mtime) <= TOL THEN o.full_hash END AS full_hash,
                   o.hashed_at
            FROM dirs od JOIN files o ON o.dir_id = od.id
            JOIN dirs nd ON nd.volume_id = $new AND nd.rel_path = od.rel_path
            JOIN files n ON n.dir_id = nd.id AND n.name = o.name
            WHERE od.volume_id = $keep AND $new = $new
            """.Replace("TOL", ScanWriter.MtimeTolerance.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Exec("""
            UPDATE files SET first_seen_at = min(files.first_seen_at, m.first_seen_at),
                   hashed_at = CASE WHEN (files.quick_hash IS NULL AND m.quick_hash IS NOT NULL) OR (files.full_hash IS NULL AND m.full_hash IS NOT NULL)
                                    THEN m.hashed_at ELSE files.hashed_at END,
                   quick_hash = COALESCE(files.quick_hash, m.quick_hash), full_hash = COALESCE(files.full_hash, m.full_hash)
            FROM temp.merge_old m WHERE m.id = files.id AND $keep = $keep AND $new = $new
            """);
        Exec("DROP TABLE temp.merge_old");
        foreach (var t in new[] { "dirs", "scan_roots", "ext_stats", "scan_errors" })
        {
            Exec($"DELETE FROM {t} WHERE volume_id = $keep");
            Exec($"UPDATE {t} SET volume_id = $keep WHERE volume_id = $new");
        }
        Exec("""
            UPDATE volumes SET (last_scanned_at, last_scan_source) = (SELECT last_scanned_at, last_scan_source FROM volumes WHERE id = $new),
                   location_note = COALESCE(location_note, (SELECT location_note FROM volumes WHERE id = $new)),
                   disabled_presets = COALESCE(disabled_presets, (SELECT disabled_presets FROM volumes WHERE id = $new)),
                   extra_rules = COALESCE(extra_rules, (SELECT extra_rules FROM volumes WHERE id = $new))
            WHERE id = $keep
            """);
        Exec("DELETE FROM volumes WHERE id = $new");
        tx.Commit();
        return true;
    }

    private static string DefaultDisplayName(VolumeProbe p)
    {
        if (p.Kind == MediaKind.Network) return p.RootPath.TrimEnd('\\').Split('\\')[^1];   // 共有名（ツリーではホストの下に並ぶ）
        var letter = p.RootPath.TrimEnd('\\');
        var size = p.TotalBytes is long t ? $" {FormatSize(t)}" : "";
        return string.IsNullOrEmpty(p.Label) ? $"{letter}{size}" : $"{p.Label}{size}";
    }

    public static string FormatSize(long bytes)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB", "PB" };
        double v = bytes;
        int i = 0;
        while (v >= 1000 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.#} {u[i]}";
    }

    /// <summary>
    /// 今つながっているドライブ（割り当て済みのネットワークドライブを含む）を調べ、登録済みのボリュームの「最後の場所」を更新する。
    /// 外付けHDD のドライブレターが変わっても、ID ファイル（無ければシリアル番号）で見つけ直す。新しい登録はしない。
    /// </summary>
    /// <returns>場所が変わったボリュームの数と、まだ登録していないドライブ</returns>
    public MountRefresh RefreshMounts()
    {
        int changed = 0;
        var unregistered = new List<VolumeProbe>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in DriveInfo.GetDrives())
        {
            string root;
            try
            {
                if (d.DriveType is DriveType.CDRom or DriveType.Ram or DriveType.NoRootDirectory) continue;
                if (!d.IsReady) continue;
                root = VolumeIdentifier.Locate(d.RootDirectory.FullName).RootPath;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }
            if (!seen.Add(root)) continue;

            VolumeProbe probe;
            try { probe = VolumeIdentifier.Probe(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            bool fixedUp = false;
            var vol = probe.IdFileUid != null ? FindByUid(probe.IdFileUid) : FindByFallback(probe, out fixedUp);
            if (fixedUp) changed++;
            if (vol == null)
            {
                unregistered.Add(probe);
                continue;
            }
            if (string.Equals(vol.LastMount, probe.RootPath, StringComparison.OrdinalIgnoreCase)) continue;
            _db.Exec("UPDATE volumes SET last_mount = $m, free_bytes = $f WHERE id = $id",
                ("$m", probe.RootPath), ("$f", probe.FreeBytes), ("$id", vol.Id));
            if (!fixedUp) changed++;
        }
        return new MountRefresh(changed, unregistered);
    }

    /// <summary>最後に見つけた場所に、同じボリュームが今もつながっているか。</summary>
    public static bool IsOnline(VolumeRecord v)
    {
        if (string.IsNullOrEmpty(v.LastMount) || !Directory.Exists(v.LastMount)) return false;
        return v.IdMethod switch
        {
            IdMethod.IdFile => IdFile.TryRead(v.LastMount)?.Uid == v.Uid,
            IdMethod.Fingerprint => v.Serial == null || VolumeIdentifier.TryGetSerial(v.LastMount) == v.Serial,
            _ => true,   // UNC はパスそのものが識別子
        };
    }

    /// <summary>今つながっているボリュームと、そのルート。</summary>
    public IReadOnlyDictionary<long, string> OnlineMounts()
        => All().Where(IsOnline).ToDictionary(v => v.Id, v => v.LastMount!);

    public long EnsureHost(string name, bool maybeNas)
    {
        var id = _db.Scalar("SELECT id FROM hosts WHERE name = $n", ("$n", name));
        if (id != null) return (long)id;
        return (long)_db.Scalar("INSERT INTO hosts(name, kind) VALUES ($n, $k) RETURNING id",
            ("$n", name), ("$k", maybeNas && name.StartsWith("LS-", StringComparison.OrdinalIgnoreCase) ? "nas" : "pc"))!;
    }

    public VolumeRecord? FindByUid(string uid) => Query("WHERE v.uid = $p", uid).FirstOrDefault();

    public VolumeRecord? Get(long id) => Query("WHERE v.id = $p", id).FirstOrDefault();

    public IReadOnlyList<VolumeRecord> All() => Query("", null);

    private List<VolumeRecord> Query(string where, object? p)
    {
        using var cmd = _db.Command($"""
            SELECT v.id, v.uid, v.id_method, v.label, v.fs_type, v.serial, v.total_bytes, v.free_bytes, v.media_kind, v.disk_model,
                   v.display_name, v.location_note, v.host_id, h.name, v.last_mount, v.registered_at, v.last_scanned_at,
                   v.last_scan_source, v.disabled_presets, v.extra_rules
            FROM volumes v LEFT JOIN hosts h ON h.id = v.host_id
            {where}
            ORDER BY h.name, v.display_name
            """, ("$p", p));
        using var r = cmd.ExecuteReader();
        var list = new List<VolumeRecord>();
        while (r.Read())
        {
            list.Add(new VolumeRecord
            {
                Id = r.GetInt64(0),
                Uid = r.GetString(1),
                IdMethod = ParseMethod(r.GetString(2)),
                Label = Str(r, 3),
                FileSystem = Str(r, 4),
                Serial = r.IsDBNull(5) ? null : (uint)r.GetInt64(5),
                TotalBytes = r.IsDBNull(6) ? null : r.GetInt64(6),
                FreeBytes = r.IsDBNull(7) ? null : r.GetInt64(7),
                Kind = ParseKind(r.GetString(8)),
                DiskModel = Str(r, 9),
                DisplayName = r.GetString(10),
                LocationNote = Str(r, 11),
                HostId = r.IsDBNull(12) ? null : r.GetInt64(12),
                HostName = Str(r, 13),
                LastMount = Str(r, 14),
                RegisteredAt = r.GetString(15),
                LastScannedAt = Str(r, 16),
                LastScanSource = Str(r, 17),
                DisabledPresets = Lines(Str(r, 18)),
                ExtraRules = Lines(Str(r, 19)),
            });
        }
        return list;
    }

    public void UpdateInfo(long volumeId, string displayName, string? locationNote)
        => _db.Exec("UPDATE volumes SET display_name = $n, location_note = $l WHERE id = $id",
            ("$n", displayName), ("$l", locationNote), ("$id", volumeId));

    public void UpdateExcludeOverrides(long volumeId, IEnumerable<string> disabledPresets, IEnumerable<string> extraRules)
        => _db.Exec("UPDATE volumes SET disabled_presets = $d, extra_rules = $e WHERE id = $id",
            ("$d", string.Join('\n', disabledPresets)), ("$e", string.Join('\n', extraRules)), ("$id", volumeId));

    /// <summary>
    /// フォルダをこのボリュームの除外ルールに加え、今ある記録からもすぐに消す（再スキャン不要）。
    /// </summary>
    /// <returns>消したファイルの数</returns>
    public long ExcludeFolder(long volumeId, string relPath)
    {
        relPath = relPath.Trim('\\');
        if (relPath.Length == 0) throw new ArgumentException("ボリューム全体は除外できません");
        var vol = Get(volumeId) ?? throw new ArgumentException("ボリュームが見つかりません");
        var rule = "\\" + relPath + "\\";
        if (!vol.ExtraRules.Contains(rule, StringComparer.OrdinalIgnoreCase))
            UpdateExcludeOverrides(volumeId, vol.DisabledPresets, vol.ExtraRules.Append(rule));

        // スキャン対象フォルダそのものを除外したら、スキャン対象からも外す
        _db.Exec("DELETE FROM scan_roots WHERE volume_id = $v AND (rel_path = $r OR substr(rel_path, 1, length($r) + 1) = $r || '\\')",
            ("$v", volumeId), ("$r", relPath));

        var keep = KeepRels(volumeId);
        using var tx = _db.Connection.BeginTransaction();
        long removed;
        using (var cnt = _db.Command("""
            SELECT COUNT(*) FROM files f JOIN dirs d ON d.id = f.dir_id
            WHERE d.volume_id = $v AND (d.rel_path = $r OR substr(d.rel_path, 1, length($r) + 1) = $r || '\')
            """, ("$v", volumeId), ("$r", relPath)))
        {
            cnt.Transaction = tx;
            removed = (long)cnt.ExecuteScalar()!;
        }
        using (var del = _db.Command("DELETE FROM dirs WHERE volume_id = $v AND rel_path = $r", ("$v", volumeId), ("$r", relPath)))
        {
            del.Transaction = tx;
            del.ExecuteNonQuery();   // 子フォルダ・ファイルは連鎖で消える
        }
        DirAggregates.Recalculate(_db.Connection, tx, volumeId, keep.Contains);
        tx.Commit();
        return removed;
    }

    /// <summary>空でもツリーから消さないフォルダ（スキャン対象フォルダとその親）。</summary>
    private HashSet<string> KeepRels(long volumeId)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "" };
        foreach (var r in Roots(volumeId))
            for (string? p = r.RelPath; p != null; p = ScanWriter.ParentOf(p)) keep.Add(p);
        return keep;
    }

    // ---- スキャン対象フォルダ ----

    public IReadOnlyList<ScanRootRecord> Roots(long volumeId)
    {
        using var cmd = _db.Command("SELECT id, volume_id, rel_path, enabled, last_scanned_at FROM scan_roots WHERE volume_id = $v ORDER BY rel_path",
            ("$v", volumeId));
        using var r = cmd.ExecuteReader();
        var list = new List<ScanRootRecord>();
        while (r.Read())
            list.Add(new ScanRootRecord(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetInt64(3) != 0, Str(r, 4)));
        return list;
    }

    public void AddRoot(long volumeId, string relPath)
        => _db.Exec("INSERT INTO scan_roots(volume_id, rel_path) VALUES ($v, $p) ON CONFLICT(volume_id, rel_path) DO UPDATE SET enabled = 1",
            ("$v", volumeId), ("$p", relPath.Trim('\\')));

    public bool RemoveRoot(long volumeId, string relPath)
        => _db.Exec("DELETE FROM scan_roots WHERE volume_id = $v AND rel_path = $p COLLATE NOCASE", ("$v", volumeId), ("$p", relPath.Trim('\\'))) > 0;

    public void SetRootEnabled(long rootId, bool enabled)
        => _db.Exec("UPDATE scan_roots SET enabled = $e WHERE id = $id", ("$e", enabled ? 1 : 0), ("$id", rootId));

    // ---- 変換 ----

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static IReadOnlyList<string> Lines(string? s)
        => string.IsNullOrWhiteSpace(s) ? Array.Empty<string>() : s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string KindText(MediaKind k) => k switch
    {
        MediaKind.Fixed => "fixed",
        MediaKind.External => "external",
        MediaKind.Network => "network",
        _ => "unknown",
    };

    public static MediaKind ParseKind(string s) => s switch
    {
        "fixed" => MediaKind.Fixed,
        "external" => MediaKind.External,
        "network" => MediaKind.Network,
        _ => MediaKind.Unknown,
    };

    public static string MethodText(IdMethod m) => m switch
    {
        IdMethod.IdFile => "idfile",
        IdMethod.Fingerprint => "fingerprint",
        _ => "unc",
    };

    public static IdMethod ParseMethod(string s) => s switch
    {
        "idfile" => IdMethod.IdFile,
        "fingerprint" => IdMethod.Fingerprint,
        _ => IdMethod.Unc,
    };
}
