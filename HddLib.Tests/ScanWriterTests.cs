using HddLib.Core.Scanning;
using HddLib.Data;

namespace HddLib.Tests;

/// <summary>一時フォルダにダミーのファイルを作り、スキャン→DB 反映→再スキャンを確かめる。</summary>
public sealed class ScanWriterTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbPath;
    private readonly CatalogDb _db;
    private readonly long _volumeId;
    private readonly ScanOptions _options;

    public ScanWriterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "hddlib_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root + "_db", "catalog.db");
        _db = CatalogDb.Open(_dbPath);
        _volumeId = (long)_db.Scalar("""
            INSERT INTO volumes(uid, id_method, media_kind, display_name, registered_at, last_mount)
            VALUES ('test', 'idfile', 'fixed', 'テスト', '2026-01-01T00:00:00Z', $m) RETURNING id
            """, ("$m", _root + "\\"))!;
        _options = new ScanOptions
        {
            Rules = ExcludeRuleSet.Compile(new[] { "skip\\" }),
            Extensions = new ExtensionFilter(new[] { ("jpg", "画像"), ("fits", "天体") }),
        };
    }

    private void Write(string rel, int size, DateTime? mtime = null)
    {
        var p = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, new byte[size]);
        if (mtime != null) File.SetLastWriteTimeUtc(p, mtime.Value);
    }

    private ApplyResult Scan(string scope = "", string now = "2026-01-01T00:00:00Z")
    {
        using var w = new ScanWriter(_db, _volumeId, scope, now, scope.Length == 0, new[] { "" });
        new FileSystemScanner().Scan(_root, scope, _options, w);
        return w.Complete();
    }

    private long FileCount() => (long)_db.Scalar("SELECT COUNT(*) FROM files")!;

    [Fact]
    public void FirstScan_RecordsTargetFilesOnly_AndAggregates()
    {
        Write(@"写真\2024\a.jpg", 100);
        Write(@"写真\2024\b.JPG", 200);
        Write(@"天体\M42\light_001.fits", 1000);
        Write(@"天体\M42\notes.dll", 5);     // 対象外の拡張子
        Write(@"skip\c.jpg", 10);            // 除外フォルダ
        Write(@"空\x.dll", 1);               // 対象ファイルの無いフォルダ

        var r = Scan();
        Assert.Equal(3, r.Added);
        Assert.Equal(3, FileCount());

        Assert.Equal(1300L, _db.Scalar("SELECT total_size FROM dirs WHERE rel_path = ''"));
        Assert.Equal(300L, _db.Scalar("SELECT total_size FROM dirs WHERE rel_path = '写真'"));
        Assert.Equal(2L, _db.Scalar("SELECT file_count FROM dirs WHERE rel_path = '写真\\2024'"));
        // 対象ファイルの無いフォルダ・除外フォルダはツリーに残さない
        Assert.Null(_db.Scalar("SELECT id FROM dirs WHERE rel_path = '空'"));
        Assert.Null(_db.Scalar("SELECT id FROM dirs WHERE rel_path = 'skip'"));
        // 対象外の拡張子は集計だけ
        Assert.Equal(2L, _db.Scalar("SELECT file_count FROM ext_stats WHERE ext = 'dll'"));
        // 親子のつながり
        Assert.Equal(_db.Scalar("SELECT id FROM dirs WHERE rel_path = '写真'"), _db.Scalar("SELECT parent_id FROM dirs WHERE rel_path = '写真\\2024'"));
    }

    [Fact]
    public void Rescan_DetectsAddChangeRemove_AndKeepsFirstSeen()
    {
        Write(@"a\keep.jpg", 100, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Write(@"a\change.jpg", 100, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Write(@"a\gone.jpg", 100);
        Scan(now: "2026-01-01T00:00:00Z");
        _db.Exec("UPDATE files SET full_hash = x'01' WHERE name IN ('keep.jpg', 'change.jpg')");

        Write(@"a\change.jpg", 150, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.Delete(Path.Combine(_root, @"a\gone.jpg"));
        Write(@"b\new.fits", 10);

        var r = Scan(now: "2026-02-01T00:00:00Z");
        Assert.Equal(1, r.Added);
        Assert.Equal(1, r.Changed);
        Assert.Equal(1, r.Unchanged);
        Assert.Equal(1, r.Removed);

        Assert.Equal("2026-01-01T00:00:00Z", _db.Scalar("SELECT first_seen_at FROM files WHERE name = 'keep.jpg'"));
        Assert.Equal("2026-02-01T00:00:00Z", _db.Scalar("SELECT last_seen_at FROM files WHERE name = 'keep.jpg'"));
        Assert.NotNull(_db.Scalar("SELECT full_hash FROM files WHERE name = 'keep.jpg'"));     // 変わっていなければハッシュを残す
        Assert.Null(_db.Scalar("SELECT full_hash FROM files WHERE name = 'change.jpg'"));      // 変わったら消す
        Assert.Equal(150L, _db.Scalar("SELECT size FROM files WHERE name = 'change.jpg'"));
    }

    [Fact]
    public void Rescan_RemovesDeletedFolderTree()
    {
        Write(@"keep\k.jpg", 10);
        Write(@"old\1.jpg", 100);
        Write(@"old\sub\2.jpg", 200);
        Write(@"old\sub\deep\3.jpg", 300);
        Scan(now: "2026-01-01T00:00:00Z");
        _db.Exec("UPDATE files SET quick_hash = x'01'");

        Directory.Delete(Path.Combine(_root, "old"), true);
        var r = Scan(now: "2026-02-01T00:00:00Z");

        Assert.Equal(3, r.Removed);
        Assert.Equal(1, FileCount());
        // フォルダの行も子・孫まで残らない
        Assert.Equal(0L, _db.Scalar("SELECT COUNT(*) FROM dirs WHERE rel_path = 'old' OR rel_path LIKE 'old\\%'"));
        // 親（ルート）の合計も消えた分だけ減る
        Assert.Equal(10L, _db.Scalar("SELECT total_size FROM dirs WHERE rel_path = ''"));
        Assert.Equal(1L, _db.Scalar("SELECT file_count FROM dirs WHERE rel_path = ''"));
    }

    [Fact]
    public void PartialScan_TouchesOnlyScope()
    {
        Write(@"a\1.jpg", 1);
        Write(@"b\2.jpg", 1);
        Scan();

        File.Delete(Path.Combine(_root, @"a\1.jpg"));
        File.Delete(Path.Combine(_root, @"b\2.jpg"));
        Write(@"b\3.jpg", 1);

        var r = Scan("b", now: "2026-03-01T00:00:00Z");
        Assert.Equal(1, r.Added);
        Assert.Equal(1, r.Removed);
        // a は範囲外なので消えたファイルもそのまま
        Assert.NotNull(_db.Scalar("SELECT id FROM files WHERE name = '1.jpg'"));
        Assert.Null(_db.Scalar("SELECT id FROM files WHERE name = '2.jpg'"));
        Assert.Equal("2026-03-01T00:00:00Z", _db.Scalar("SELECT last_scanned_at FROM dirs WHERE rel_path = 'b'"));
    }

    [Fact]
    public void RescanWithinSameSecond_StillRemovesDeletedFiles()
    {
        Write(@"a\sub\1.txt.jpg", 1);
        Write(@"a\sub\2.jpg", 1);
        Scan("a", now: "2026-08-01T00:00:00Z");
        File.Delete(Path.Combine(_root, @"a\sub\1.txt.jpg"));
        Directory.CreateDirectory(Path.Combine(_root, @"a\empty"));
        var r = Scan("a", now: "2026-08-01T00:00:00Z");   // 同じ調査日時
        Assert.Equal(1, r.Removed);
        Assert.Equal(1, FileCount());
    }

    [Fact]
    public void SameNameDifferentCase_IsSameFile()
    {
        Write(@"a\Photo.jpg", 1);
        Scan();
        File.Move(Path.Combine(_root, @"a\Photo.jpg"), Path.Combine(_root, @"a\photo.jpg"));
        var r = Scan(now: "2026-05-01T00:00:00Z");
        Assert.Equal(0, r.Added);
        Assert.Equal(1, FileCount());
        Assert.Equal("photo.jpg", _db.Scalar("SELECT name FROM files"));
    }

    [Fact]
    public void ErroredFolder_KeepsPreviousRecords()
    {
        Write(@"a\1.jpg", 1);
        Write(@"b\2.jpg", 1);
        Scan();

        // b を読めなかったことにする
        using (var w = new ScanWriter(_db, _volumeId, "", "2026-04-01T00:00:00Z", true, new[] { "" }))
        {
            w.OnDirectory("");
            w.OnDirectory("a");
            w.OnFile(new ScannedFile("a", "1.jpg", "jpg", 1, 0, 0, 0));
            w.OnError("b", "アクセス拒否");
            var r = w.Complete();
            Assert.Equal(0, r.Removed);
        }
        Assert.NotNull(_db.Scalar("SELECT id FROM files WHERE name = '2.jpg'"));
        Assert.Equal(1L, _db.Scalar("SELECT COUNT(*) FROM scan_errors"));
    }

    [Fact]
    public void UnreadableScope_LeavesDbUnchanged()
    {
        Write(@"a\1.jpg", 1);
        Scan();
        using var w = new ScanWriter(_db, _volumeId, "a", "2026-04-01T00:00:00Z", false, new[] { "" });
        w.OnError("a", "アクセス拒否");
        Assert.Throws<IOException>(() => w.Complete());
        Assert.Equal(1, FileCount());
    }

    [Fact]
    public void CancelledScan_LeavesDbUnchanged()
    {
        Write(@"a\1.jpg", 1);
        Scan();
        File.Delete(Path.Combine(_root, @"a\1.jpg"));
        Write(@"a\2.jpg", 1);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using (var w = new ScanWriter(_db, _volumeId, "", "2026-06-01T00:00:00Z", true, new[] { "" }))
        {
            var s = new FileSystemScanner().Scan(_root, "", _options, w, ct: cts.Token);
            Assert.True(s.Cancelled);
            w.Abort();
        }
        Assert.NotNull(_db.Scalar("SELECT id FROM files WHERE name = '1.jpg'"));
        Assert.Null(_db.Scalar("SELECT id FROM files WHERE name = '2.jpg'"));
    }

    [Fact]
    public void MultipleRoots_KeepEachOther_AndAccumulateExtStats()
    {
        Write(@"Users\taro\Pictures\a.jpg", 1);
        Write(@"Users\taro\Pictures\x.dll", 1);
        Write(@"AstroData\m42.fits", 1);
        Write(@"AstroData\y.dll", 1);
        Write(@"Other\b.jpg", 1);          // スキャン対象外
        var roots = new[] { @"Users\taro", "AstroData" };

        _db.Exec("DELETE FROM ext_stats");
        foreach (var root in roots)
        {
            using var w = new ScanWriter(_db, _volumeId, root, "2026-07-01T00:00:00Z", true, roots);
            new FileSystemScanner().Scan(_root, root, _options, w);
            w.Complete();
        }
        Assert.Equal(2, FileCount());
        Assert.Null(_db.Scalar("SELECT id FROM files WHERE name = 'b.jpg'"));
        Assert.Equal(2L, _db.Scalar("SELECT file_count FROM ext_stats WHERE ext = 'dll'"));
        // 親フォルダ（Users）はツリーのために残り、合計にも入る
        Assert.Equal(2L, _db.Scalar("SELECT file_count FROM dirs WHERE rel_path = ''"));
        Assert.Equal(1L, _db.Scalar("SELECT file_count FROM dirs WHERE rel_path = 'Users'"));
    }

    [Fact]
    public void Find_FiltersByScopeExtensionSizeAndDate()
    {
        Write(@"天体\M42\a.fits", 2000, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Write(@"天体\M31\b.fits", 10, DateTime.UtcNow);
        Write(@"天体2\c.fits", 10);   // 「天体」で前方一致するが範囲外
        Write(@"写真\d.jpg", 5000);
        Scan();
        var s = new SearchRepository(_db);

        Assert.Equal(2, s.Find(new FileQuery { VolumeId = _volumeId, UnderRelPath = "天体" }).Count);
        Assert.Equal(3, s.Find(new FileQuery { Extensions = new[] { "fits" } }).Count);
        Assert.Equal(2, s.Find(new FileQuery { MinSize = 1000 }).Count);
        Assert.Single(s.Find(new FileQuery { Extensions = new[] { "fits" }, ModifiedBeforeUtc = new DateTime(2021, 1, 1) }));
        Assert.Equal("d.jpg", s.Find(new FileQuery { OrderBySizeDesc = true })[0].Name);
    }

    [Fact]
    public void SameNameAndSize_FindsCopiesInOtherFolders()
    {
        Write(@"a\IMG_1.jpg", 100);
        Write(@"b\img_1.JPG", 100);
        Write(@"c\IMG_1.jpg", 99);
        Scan();
        var s = new SearchRepository(_db);
        var id = (long)_db.Scalar("SELECT f.id FROM files f JOIN dirs d ON d.id = f.dir_id WHERE d.rel_path = 'a'")!;
        var copies = s.SameNameAndSize(id);
        Assert.Single(copies);
        Assert.Equal("b", copies[0].DirRel);
    }

    [Fact]
    public void ExcludeFolder_RemovesRecordsAndAddsRule()
    {
        Write(@"keep\1.jpg", 10);
        Write(@"drop\sub\2.jpg", 20);
        Write(@"drop\3.jpg", 30);
        _db.Exec("INSERT INTO scan_roots(volume_id, rel_path) VALUES ($v, '')", ("$v", _volumeId));
        Scan();

        var repo = new VolumeRepository(_db);
        Assert.Equal(2, repo.ExcludeFolder(_volumeId, "drop"));
        Assert.Equal(1, FileCount());
        Assert.Null(_db.Scalar("SELECT id FROM dirs WHERE rel_path = 'drop'"));
        Assert.Equal(10L, _db.Scalar("SELECT total_size FROM dirs WHERE rel_path = ''"));
        Assert.Contains(@"\drop\", repo.Get(_volumeId)!.ExtraRules);
    }

    [Fact]
    public void Search_FindsJapaneseSubstring_AndShortTerms()
    {
        Write(@"天体\オリオン大星雲_M42_001.fits", 1);
        Write(@"天体\アンドロメダ_M31.fits", 1);
        Write(@"写真\IMG_0001.jpg", 1);
        Scan();

        var s = new SearchRepository(_db);
        Assert.Single(s.SearchFiles("大星雲"));
        Assert.Single(s.SearchFiles("m42"));          // 大文字小文字を区別しない
        Assert.Equal(2, s.SearchFiles("fits").Count);
        Assert.Single(s.SearchFiles("31"));           // 2文字は LIKE
        Assert.Single(s.SearchFiles("オリオン 001"));  // 複数語は AND
        Assert.Single(s.SearchFiles("オリオン and 001"));
        Assert.Equal(2, s.SearchFiles("オリオン or アンドロメダ").Count);   // OR
        Assert.Equal(2, s.SearchFiles("M42|M31").Count);
        Assert.Equal(2, s.SearchFiles("オリオン 001 OR IMG").Count);      // (オリオン AND 001) OR IMG
        Assert.Empty(s.SearchFiles("オリオン アンドロメダ"));
        Assert.Empty(s.SearchFiles("存在しない名前"));

        var hit = s.SearchFiles("IMG_0001")[0];
        Assert.Equal(Path.Combine(_root, @"写真\IMG_0001.jpg"), hit.FullPath);
    }

    public void Dispose()
    {
        _db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
        try { Directory.Delete(Path.GetDirectoryName(_dbPath)!, true); } catch { }
    }
}
