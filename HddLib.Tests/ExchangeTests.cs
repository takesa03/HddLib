using HddLib.Core.Scanning;
using HddLib.Data;

namespace HddLib.Tests;

/// <summary>他PCのカタログ（.hddlib）の書き出し・取り込み。</summary>
public sealed class ExchangeTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "hddlib_ex_" + Guid.NewGuid().ToString("N"));
    private readonly ScanOptions _options = new() { Extensions = new ExtensionFilter(new[] { ("jpg", "画像") }) };

    private (CatalogDb Db, long VolumeId) NewCatalog(string name, string uid, string volRoot, string now, params string[] files)
    {
        Directory.CreateDirectory(volRoot);
        var db = CatalogDb.Open(Path.Combine(_base, name, "catalog.db"));
        var host = new VolumeRepository(db).EnsureHost("PC-" + name, false);
        var vid = (long)db.Scalar("""
            INSERT INTO volumes(uid, id_method, media_kind, display_name, registered_at, last_mount, host_id)
            VALUES ($u, 'idfile', 'fixed', $n, '2026-01-01T00:00:00Z', $m, $h) RETURNING id
            """, ("$u", uid), ("$n", "Vol-" + name), ("$m", volRoot), ("$h", host))!;
        foreach (var f in files)
        {
            var p = Path.Combine(volRoot, f);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, new byte[10]);
        }
        using (var w = new ScanWriter(db, vid, "", now, true, new[] { "" }))
        {
            new FileSystemScanner().Scan(volRoot, "", _options, w);
            w.Complete();
        }
        db.Exec("UPDATE volumes SET last_scanned_at = $n WHERE id = $v", ("$n", now), ("$v", vid));
        db.Exec("UPDATE files SET quick_hash = x'0102'");
        return (db, vid);
    }

    [Fact]
    public void ExportImport_AddsVolumeWithTreeAndHashes_AndSearchWorks()
    {
        var (other, _) = NewCatalog("other", "id:other", Path.Combine(_base, "volO") + "\\", "2026-05-01T00:00:00Z",
            @"写真\2024\a.jpg", @"写真\2025\b.jpg");
        var (main, _) = NewCatalog("main", "id:main", Path.Combine(_base, "volM") + "\\", "2026-05-01T00:00:00Z", @"x\c.jpg");

        var file = Path.Combine(_base, "other.hddlib");
        new CatalogExchange(other).Export(file);
        other.Dispose();

        var ex = new CatalogExchange(main);
        var plan = Assert.Single(ex.Plan(file));
        Assert.Equal(ImportAction.Add, plan.Action);
        Assert.Equal(2, plan.FileCount);

        var r = ex.Import(file);
        Assert.Equal(1, r.Added);
        Assert.Equal(2, r.Files);

        var vol = new VolumeRepository(main).FindByUid("id:other")!;
        Assert.Equal("PC-other", vol.HostName);
        Assert.Equal("import", vol.LastScanSource);
        var s = new SearchRepository(main);
        var hit = Assert.Single(s.SearchFiles("b.jpg"));
        Assert.Equal(@"写真\2025", hit.DirRel);
        // 親子のつながりと集計
        var root = s.RootDir(vol.Id)!;
        Assert.Equal(2, root.FileCount);
        var photo = Assert.Single(s.ChildDirs(root.Id));
        Assert.Equal(2, s.ChildDirs(photo.Id).Count);
        Assert.Equal(2L, main.Scalar("SELECT COUNT(*) FROM files WHERE quick_hash IS NOT NULL AND dir_id IN (SELECT id FROM dirs WHERE volume_id = $v)", ("$v", vol.Id)));

        // 同じものをもう一度取り込んでも増えない（調査日が同じなので取り込まない）
        Assert.Equal(ImportAction.SkipOlder, Assert.Single(ex.Plan(file)).Action);
        main.Dispose();
    }

    [Fact]
    public void Import_ReplacesOnlyWhenNewer_KeepsLocalName()
    {
        // メイン側に同じ uid のボリュームがあり、名前を付け直してある
        var (main, mvid) = NewCatalog("main", "id:shared", Path.Combine(_base, "volM") + "\\", "2026-03-01T00:00:00Z", @"old\1.jpg");
        new VolumeRepository(main).UpdateInfo(mvid, "天体撮影 8TB #1", "押入れ 箱A");

        var (newer, _) = NewCatalog("newer", "id:shared", Path.Combine(_base, "volN") + "\\", "2026-06-01T00:00:00Z", @"new\2.jpg", @"new\3.jpg");
        newer.Exec("UPDATE files SET quick_hash = NULL");   // 他PCではハッシュを計算していない
        var newerFile = Path.Combine(_base, "newer.hddlib");
        new CatalogExchange(newer).Export(newerFile);
        newer.Dispose();

        var (older, _) = NewCatalog("older", "id:shared", Path.Combine(_base, "volX") + "\\", "2026-01-01T00:00:00Z", @"x\9.jpg");
        var olderFile = Path.Combine(_base, "older.hddlib");
        new CatalogExchange(older).Export(olderFile);
        older.Dispose();

        var ex = new CatalogExchange(main);
        Assert.Equal(1, ex.Import(olderFile).Skipped);             // 古いものは取り込まない
        Assert.Single(new SearchRepository(main).SearchFiles("1.jpg"));

        var r = ex.Import(newerFile);
        Assert.Equal(1, r.Replaced);
        var s = new SearchRepository(main);
        Assert.Empty(s.SearchFiles("1.jpg"));                       // 置き換わった
        Assert.Equal(2, s.SearchFiles("jpg").Count);
        var v = new VolumeRepository(main).Get(mvid)!;
        Assert.Equal("天体撮影 8TB #1", v.DisplayName);               // このPCで付けた名前は残す
        Assert.Equal("押入れ 箱A", v.LocationNote);
        Assert.Equal("2026-06-01T00:00:00Z", v.LastScannedAt);

        Assert.Equal(1, ex.Import(olderFile, force: true).Replaced); // 強制なら古くても置き換え

        // 変わっていないファイルのハッシュは置き換えても残る
        main.Exec("UPDATE files SET quick_hash = x'AA'");
        new CatalogExchange(main).Import(newerFile, force: true);
        main.Exec("UPDATE files SET quick_hash = x'BB'");
        Assert.Equal(1, ex.Import(olderFile, force: true).Replaced);
        Assert.Equal(1L, main.Scalar("SELECT COUNT(*) FROM files WHERE quick_hash IS NOT NULL"));
        main.Dispose();
    }

    [Fact]
    public void Import_RejectsNonCatalogFile()
    {
        var (main, _) = NewCatalog("main", "id:m", Path.Combine(_base, "volM") + "\\", "2026-01-01T00:00:00Z");
        var bad = Path.Combine(_base, "bad.hddlib");
        File.WriteAllText(bad, "not a database");
        Assert.Throws<InvalidDataException>(() => new CatalogExchange(main).Plan(bad));
        main.Dispose();
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_base, true); } catch { }
    }
}
