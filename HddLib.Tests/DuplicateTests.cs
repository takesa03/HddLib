using HddLib.Core.Hashing;
using HddLib.Core.Scanning;
using HddLib.Data;

namespace HddLib.Tests;

/// <summary>2つのボリューム（一時フォルダ）を用意して、重複検出を確かめる。</summary>
public sealed class DuplicateTests : IDisposable
{
    private readonly string _base;
    private readonly string _volA, _volB;
    private readonly CatalogDb _db;
    private readonly long _idA, _idB;
    private readonly ScanOptions _options = new() { Extensions = new ExtensionFilter(new[] { ("jpg", "画像"), ("fits", "天体") }) };

    public DuplicateTests()
    {
        _base = Path.Combine(Path.GetTempPath(), "hddlib_dup_" + Guid.NewGuid().ToString("N"));
        _volA = Path.Combine(_base, "A") + "\\";
        _volB = Path.Combine(_base, "B") + "\\";
        Directory.CreateDirectory(_volA);
        Directory.CreateDirectory(_volB);
        _db = CatalogDb.Open(Path.Combine(_base, "db", "catalog.db"));
        _idA = AddVolume("A", _volA);
        _idB = AddVolume("B", _volB);
    }

    private long AddVolume(string name, string mount) => (long)_db.Scalar("""
        INSERT INTO volumes(uid, id_method, media_kind, display_name, registered_at, last_mount)
        VALUES ($u, 'unc', 'fixed', $n, '2026-01-01T00:00:00Z', $m) RETURNING id
        """, ("$u", "test:" + name), ("$n", name), ("$m", mount))!;

    private void Write(string root, string rel, byte[] content)
    {
        var p = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, content);
    }

    private static byte[] Bytes(int size, int seed)
    {
        var b = new byte[size];
        new Random(seed).NextBytes(b);
        return b;
    }

    private void ScanAll()
    {
        foreach (var (id, root) in new[] { (_idA, _volA), (_idB, _volB) })
        {
            using var w = new ScanWriter(_db, id, "", "2026-01-01T00:00:00Z", true, new[] { "" });
            new FileSystemScanner().Scan(root, "", _options, w);
            w.Complete();
            new DuplicateRepository(_db).RecomputeFolderSignatures(id);
        }
    }

    private Dictionary<long, string> Online => new() { [_idA] = _volA, [_idB] = _volB };

    [Fact]
    public void QuickHash_DiffersWhenMiddleDiffers_AndFullHashConfirms()
    {
        var big = Bytes(1_000_000, 1);
        var big2 = (byte[])big.Clone();
        big2[500_000] ^= 0xFF;     // 中央を変える → 部分ハッシュで見分けられる
        var big3 = (byte[])big.Clone();
        big3[300_000] ^= 0xFF;     // 部分ハッシュの読まない場所を変える → 全体ハッシュで見分ける
        var p1 = Path.Combine(_base, "1.bin"); File.WriteAllBytes(p1, big);
        var p2 = Path.Combine(_base, "2.bin"); File.WriteAllBytes(p2, big2);
        var p3 = Path.Combine(_base, "3.bin"); File.WriteAllBytes(p3, big3);

        Assert.NotEqual(FileHasher.QuickHash(p1), FileHasher.QuickHash(p2));
        Assert.Equal(FileHasher.QuickHash(p1), FileHasher.QuickHash(p3));
        Assert.NotEqual(FileHasher.FullHash(p1), FileHasher.FullHash(p3));
    }

    [Fact]
    public void FileGroups_FindCopiesAcrossVolumes_WithWastedSize()
    {
        var photo = Bytes(200_000, 2);
        Write(_volA, @"写真\IMG_1.jpg", photo);
        Write(_volB, @"backup\写真\IMG_1.jpg", photo);
        Write(_volB, @"backup\写真\別名.jpg", photo);     // 名前が違っても中身が同じ
        Write(_volA, @"写真\IMG_2.jpg", Bytes(200_000, 3)); // 同じサイズだが中身が違う
        Write(_volA, @"写真\only.jpg", Bytes(1234, 4));
        ScanAll();

        var repo = new DuplicateRepository(_db);
        var targets = repo.PendingQuickHash(Online);
        Assert.Equal(4, targets.Count);   // サイズが他と同じものだけ（only.jpg は対象外）
        new HashRunner(repo).RunQuick(targets);

        var groups = repo.FileGroups();
        var g = Assert.Single(groups);
        Assert.Equal(3, g.Count);
        Assert.Equal(400_000, g.Wasted);
        Assert.Equal(2, g.VolumeCount);
        Assert.False(g.Confirmed);

        new HashRunner(repo).RunFull(repo.PendingFullHash(Online, g.Size, g.QuickHash));
        Assert.True(repo.FileGroups()[0].Confirmed);
        Assert.Equal(3, repo.GroupMembers(g.Size, g.QuickHash).Count);
    }

    [Fact]
    public void FolderGroups_ReportOnlyOutermostCopy()
    {
        foreach (var root in new[] { _volA + "Astro", _volB + @"old\Astro_copy" })
        {
            Write(root, @"M42\light_1.fits", Bytes(5000, 10));
            Write(root, @"M42\light_2.fits", Bytes(5000, 11));
            Write(root, @"M31\light_1.fits", Bytes(7000, 12));
        }
        Write(_volA, @"Other\x.jpg", Bytes(10, 13));
        ScanAll();

        var groups = new DuplicateRepository(_db).FolderGroups();
        var g = Assert.Single(groups);       // M42・M31 の内側のまとまりは出さない
        Assert.Equal(2, g.Count);
        Assert.Equal(17000, g.TotalSize);
        var members = new DuplicateRepository(_db).FolderMembers(g.Signature);
        Assert.Contains(members, m => m.RelPath == "Astro");
        Assert.Contains(members, m => m.RelPath == @"old\Astro_copy");
    }

    [Fact]
    public void UniqueFiles_AreThoseWithoutCopyOnOtherVolume()
    {
        var same = Bytes(3000, 20);
        Write(_volA, @"a\backed.jpg", same);
        Write(_volB, @"b\backed.jpg", same);
        Write(_volA, @"a\lonely.jpg", Bytes(4000, 21));
        Write(_volA, @"a\dup_in_same_volume.jpg", same);  // 同じボリューム内の重複は、別ボリュームに同名が無ければ… 中身は同じ
        ScanAll();
        var repo = new DuplicateRepository(_db);
        new HashRunner(repo).RunQuick(repo.PendingQuickHash(Online));

        var a = repo.UniqueSummaries().Single(s => s.VolumeId == _idA);
        Assert.Equal(1, a.UniqueCount);    // lonely.jpg だけ（dup_in_same_volume は B に同じ中身がある）
        Assert.Equal("lonely.jpg", Assert.Single(repo.UniqueFiles(_idA)).Name);
    }

    public void Dispose()
    {
        _db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_base, true); } catch { }
    }
}
