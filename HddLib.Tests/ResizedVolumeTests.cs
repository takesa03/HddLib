using HddLib.Core.Volumes;
using HddLib.Data;

namespace HddLib.Tests;

/// <summary>ID ファイルを書けないドライブ（C: など）の容量が変わっても、二重に登録しないことを確かめる。</summary>
public sealed class ResizedVolumeTests : IDisposable
{
    private const long OldSize = 994679525376, NewSize = 994558939136;
    private readonly string _base = Path.Combine(Path.GetTempPath(), "hddlib_resize_" + Guid.NewGuid().ToString("N"));
    private readonly CatalogDb _db;
    private readonly VolumeRepository _repo;

    public ResizedVolumeTests()
    {
        _db = CatalogDb.Open(Path.Combine(_base, "main", "catalog.db"));
        _repo = new VolumeRepository(_db);
    }

    private static VolumeProbe Probe(long size, string root = @"Q:\", string? model = "MODEL", string host = "PC1", uint serial = 0x66E8EA40) => new()
    {
        RootPath = root, Label = "OS", FileSystem = "NTFS", Serial = serial, TotalBytes = size, FreeBytes = 1,
        Kind = MediaKind.Fixed, DiskModel = model, HostName = host,
    };

    private long Count(string table) => (long)_db.Scalar($"SELECT COUNT(*) FROM {table}")!;

    [Fact]
    public void SizeChanged_KeepsSameVolume()
    {
        var first = _repo.FindOrRegister(Probe(OldSize), false);
        Assert.Equal("OS 926.4 GB", first.Volume.DisplayName);

        var second = _repo.FindOrRegister(Probe(NewSize), false);
        Assert.False(second.IsNew);
        Assert.Equal(first.Volume.Id, second.Volume.Id);
        Assert.Equal(Probe(NewSize).FallbackUid, second.Volume.Uid);
        Assert.Equal("OS 926.3 GB", second.Volume.DisplayName);
        Assert.Equal(1, Count("volumes"));
    }

    [Fact]
    public void SizeChanged_KeepsCustomName()
    {
        var v = _repo.FindOrRegister(Probe(OldSize), false, "ノートPCの C").Volume;
        Assert.Equal("ノートPCの C", _repo.FindOrRegister(Probe(NewSize), false).Volume.DisplayName);
        Assert.Equal(v.Id, _repo.All().Single().Id);
    }

    [Fact]
    public void DifferentDrive_IsRegisteredSeparately()
    {
        _repo.FindOrRegister(Probe(OldSize), false);
        Assert.True(_repo.FindOrRegister(Probe(NewSize, model: "OTHER"), false).IsNew);     // 別のディスクへの丸ごとコピー
        Assert.True(_repo.FindOrRegister(Probe(NewSize - 4096, host: "PC2"), false).IsNew);        // 別の PC
        Assert.True(_repo.FindOrRegister(Probe(NewSize, serial: 1), false).IsNew);          // シリアル番号が違う
    }

    /// <summary>以前の版でできた二重登録（同じ指紋で容量だけ違う2件）を作る。</summary>
    private (long Old, long New) MakeDuplicate(string newRoot = "Users")
    {
        long Add(long size, string name, string at, string? note, string root)
        {
            var host = _repo.EnsureHost("PC1", false);
            var id = (long)_db.Scalar("""
                INSERT INTO volumes(uid, id_method, label, fs_type, serial, total_bytes, media_kind, disk_model, display_name, location_note, host_id,
                                    last_mount, registered_at, last_scanned_at, last_scan_source)
                VALUES ($u, 'fingerprint', 'OS', 'NTFS', $s, $t, 'fixed', 'MODEL', $n, $note, $h, 'Q:\', $at, $at, 'local') RETURNING id
                """, ("$u", Probe(size).FallbackUid), ("$s", (long)0x66E8EA40), ("$t", size), ("$n", name), ("$note", note), ("$h", host), ("$at", at))!;
            _db.Exec("INSERT INTO scan_roots(volume_id, rel_path, last_scanned_at) VALUES ($v, $r, $at)", ("$v", id), ("$r", root), ("$at", at));
            var top = (long)_db.Scalar("INSERT INTO dirs(volume_id, name, rel_path) VALUES ($v, '', '') RETURNING id", ("$v", id))!;
            _db.Exec("INSERT INTO dirs(volume_id, parent_id, name, rel_path) VALUES ($v, $p, 'Users', 'Users')", ("$v", id), ("$p", top));
            return id;
        }
        void File(long vol, string name, long size, string at, string? hash) => _db.Exec($"""
            INSERT INTO files(dir_id, name, ext, size, mtime, ctime, attrs, quick_hash, hashed_at, first_seen_at, last_seen_at)
            SELECT id, $n, 'jpg', $s, 1000, 1000, 0, {(hash == null ? "NULL" : $"x'{hash}'")}, $at, $at, $at FROM dirs WHERE volume_id = $v AND rel_path = 'Users'
            """, ("$n", name), ("$s", size), ("$at", at), ("$v", vol));

        var o = Add(OldSize, "OS 926.4 GB", "2026-11-29T00:00:00Z", "机の上", "Users");
        File(o, "same.jpg", 10, "2026-11-28T00:00:00Z", "01");
        File(o, "changed.jpg", 10, "2026-11-28T00:00:00Z", "02");
        File(o, "gone.jpg", 10, "2026-11-28T00:00:00Z", "03");
        var n = Add(NewSize, "OS 926.3 GB", "2026-12-27T00:00:00Z", null, newRoot);
        File(n, "same.jpg", 10, "2026-12-27T00:00:00Z", null);
        File(n, "changed.jpg", 20, "2026-12-27T00:00:00Z", null);
        File(n, "added.jpg", 10, "2026-12-27T00:00:00Z", "04");
        return (o, n);
    }

    [Fact]
    public void ExistingDuplicate_IsMerged()
    {
        var (old, _) = MakeDuplicate();
        var m = _repo.FindOrRegister(Probe(NewSize), false);

        Assert.False(m.IsNew);
        var v = Assert.Single(_repo.All());
        Assert.Equal(old, v.Id);
        Assert.Equal("OS 926.3 GB", v.DisplayName);
        Assert.Equal("机の上", v.LocationNote);
        Assert.Equal("2026-12-27T00:00:00Z", v.LastScannedAt);
        Assert.Single(_repo.Roots(old));
        Assert.Equal(2, Count("dirs"));
        // 中身は後から調べたほう
        Assert.Equal(3, Count("files"));
        Assert.Null(_db.Scalar("SELECT id FROM files WHERE name = 'gone.jpg'"));
        // 初回確認日と、変わっていないファイルのハッシュは引き継ぐ
        Assert.Equal("2026-11-28T00:00:00Z", _db.Scalar("SELECT first_seen_at FROM files WHERE name = 'same.jpg'"));
        Assert.Equal("01", _db.Scalar("SELECT hex(quick_hash) FROM files WHERE name = 'same.jpg'"));
        Assert.Null(_db.Scalar("SELECT quick_hash FROM files WHERE name = 'changed.jpg'"));
        Assert.Equal("04", _db.Scalar("SELECT hex(quick_hash) FROM files WHERE name = 'added.jpg'"));
    }

    [Fact]
    public void ExistingDuplicate_WithDifferentRoots_IsNotMerged()
    {
        var (_, n) = MakeDuplicate(newRoot: "Other");
        Assert.Equal(n, _repo.FindOrRegister(Probe(NewSize), false).Volume.Id);
        Assert.Equal(6, Count("files"));   // 記録を失わない
    }

    [Fact]
    public void Import_AfterResize_ReplacesSameVolume()
    {
        var file = Path.Combine(_base, "pc1.hddlib");
        void ExportFrom(string name, long size, string at)
        {
            using var db = CatalogDb.Open(Path.Combine(_base, name, "catalog.db"));
            var id = new VolumeRepository(db).FindOrRegister(Probe(size), false).Volume.Id;
            db.Exec("UPDATE volumes SET last_scanned_at = $a WHERE id = $v", ("$a", at), ("$v", id));
            File.Delete(file);
            new CatalogExchange(db).Export(file);
        }
        ExportFrom("a", OldSize, "2026-11-29T00:00:00Z");
        Assert.Equal(1, new CatalogExchange(_db).Import(file).Added);
        ExportFrom("b", NewSize, "2026-12-27T00:00:00Z");
        var r = new CatalogExchange(_db).Import(file);
        Assert.Equal(0, r.Added);
        Assert.Equal(1, r.Replaced);
        Assert.Equal(Probe(NewSize).FallbackUid, Assert.Single(_repo.All()).Uid);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_base, true); } catch { }
    }
}
