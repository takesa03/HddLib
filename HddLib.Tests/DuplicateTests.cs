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

    [Fact]
    public void ImageBackups_Found()
    {
        Write(_volA, @"WindowsImageBackup\PC1\Backup 2025-12-31 082645\a.jpg", Bytes(1000, 31));
        Write(_volA, @"WindowsImageBackup\PC1\Backup 2024-01-02 030405\b.jpg", Bytes(2000, 32));
        Write(_volA, @"WindowsImageBackup\PC1\Catalog\x.jpg", Bytes(10, 33));
        Write(_volB, @"old\WindowsImageBackup\PC2\Backup 2021-12-30 014606\c.jpg", Bytes(3000, 34));
        ScanAll();
        // PC のフォルダごと読めなかったもの・Logs だけ読めなかったもの
        _db.Exec(@"INSERT INTO scan_errors(volume_id, rel_path, message, at)
                   VALUES ($v, 'WindowsImageBackup\PC3', 'denied', 'x'), ($v, 'WindowsImageBackup\PC1\Logs', 'denied', 'x')", ("$v", _idA));

        var list = new ImageBackupRepository(_db).All();
        Assert.Equal(new[] { "PC1", "PC1", "PC2", "PC3" }, list.Select(b => b.Pc).ToArray());
        Assert.Equal(new DateTime(2025, 12, 31, 8, 26, 45, DateTimeKind.Utc), list[0].CreatedUtc);   // 新しい順
        Assert.Equal(1000, list[0].Size);
        Assert.Equal(@"old\WindowsImageBackup\PC2\Backup 2021-12-30 014606", list[2].RelPath);
        Assert.False(list[3].Readable);
        Assert.Null(ImageBackupRepository.ParseSetName("Catalog"));
    }

    /// <summary>範囲（フォルダ）と絞り込みの条件で、重複・バックアップ無しの一覧が絞られる。</summary>
    [Fact]
    public void FolderView_CopyStates()
    {
        var p1 = Bytes(300_000, 21);
        var p2 = Bytes(100_000, 22);
        Write(_volA, @"写真\x.jpg", p1);
        Write(_volA, @"写真\sub\y.jpg", p2);
        Write(_volA, @"写真\y_copy.jpg", p2);
        Write(_volA, @"写真\solo.jpg", Bytes(12_345, 23));
        Write(_volA, @"写真\pend.jpg", Bytes(77_777, 24));
        Write(_volB, @"bk\x.jpg", p1);
        Write(_volB, @"bk\pend.jpg", Bytes(77_777, 24));
        ScanAll();

        var repo = new DuplicateRepository(_db);
        // pend.jpg だけ部分ハッシュを計算しないでおく
        new HashRunner(repo).RunQuick(repo.PendingQuickHash(Online).Where(t => !t.Path.EndsWith("pend.jpg")).ToList());

        var scope = new DupScope(_idA, "写真", "A 写真");
        var filter = new DupFilter { Scope = scope };
        var dirs = repo.ScopeDirs(scope);
        Assert.Equal(new[] { "写真", @"写真\sub" }, dirs.Select(d => d.RelPath).Order(StringComparer.Ordinal).ToArray());

        var root = CopyTreeNode.Build(scope, dirs, repo.DirCopyStats(filter), "写真")!;
        Assert.Equal(5, root.Files);
        Assert.Equal(1, root.OtherVolume);     // x
        Assert.Equal(2, root.SameVolumeOnly);  // y, y_copy
        Assert.Equal(1, root.Pending);         // pend（相手が未計算）
        Assert.Equal(1, root.NoCopy);          // solo
        Assert.Equal(@"写真\sub", Assert.Single(root.Children).RelPath);
        Assert.Same(root.Children[0], root.Find(@"写真\sub"));

        var top = dirs.Single(d => d.RelPath == "写真");
        var files = repo.DirFileCopies(_idA, "写真", top.DirId, false, filter).ToDictionary(f => f.Hit.Name);
        Assert.Equal(4, files.Count);
        Assert.Equal(CopyState.OtherVolume, files["x.jpg"].State);
        Assert.Equal("B", files["x.jpg"].CopyVolumes);
        Assert.Equal(1, files["x.jpg"].Copies);
        Assert.Equal(CopyState.SameVolume, files["y_copy.jpg"].State);
        Assert.Equal(CopyState.None, files["solo.jpg"].State);
        Assert.Equal(CopyState.Pending, files["pend.jpg"].State);
        Assert.Equal(5, repo.DirFileCopies(_idA, "写真", top.DirId, true, filter).Count);   // 下のフォルダも

        // 範囲の中どうしだけなら、外にしか相手の無い x と pend はコピー無し
        var inside = repo.DirFileCopies(_idA, "写真", top.DirId, false, filter with { InsideOnly = true }).ToDictionary(f => f.Hit.Name);
        Assert.Equal(CopyState.None, inside["x.jpg"].State);
        Assert.Equal(CopyState.None, inside["pend.jpg"].State);
        Assert.Equal(CopyState.SameVolume, inside["y_copy.jpg"].State);

        // 語で絞ると数も絞られる
        var named = CopyTreeNode.Build(scope, dirs, repo.DirCopyStats(filter with { Text = "copy" }), "写真")!;
        Assert.Equal(1, named.Files);
        Assert.Empty(named.Children);
    }

    [Fact]
    public void Filters_And_FolderScope()
    {
        var p1 = Bytes(300_000, 11);
        var p2 = Bytes(100_000, 12);
        var p3 = Bytes(50_000, 13);
        Write(_volA, @"写真\x.jpg", p1);
        Write(_volA, @"写真\sub\y.jpg", p2);
        Write(_volA, @"写真\y_copy.jpg", p2);
        Write(_volA, @"作業\z.jpg", p2);
        Write(_volA, @"作業\w.jpg", p3);
        Write(_volB, @"bk\x.jpg", p1);
        Write(_volB, @"bk\w2.jpg", p3);
        Write(_volB, @"bk\w3.jpg", p3);
        ScanAll();

        var repo = new DuplicateRepository(_db);
        var scope = new DupScope(_idA, "写真", "A 写真");

        // 範囲に関係するものだけ部分ハッシュを計算する（w は範囲の中に同じサイズが無いので対象外）
        var targets = repo.PendingQuickHash(Online, 1, scope);
        Assert.Equal(5, targets.Count);   // x, y, y_copy, z, bk\x
        // スキャン直後用: 範囲の中だけ（外の相手 z・bk\x は読まない）
        Assert.Equal(new[] { "x.jpg", "y.jpg", "y_copy.jpg" },
            repo.PendingQuickHashInside(Online, scope).Select(t => Path.GetFileName(t.Path)).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal((5L, 0L), repo.PendingQuickHashCount(Online, scope));
        Assert.Equal((0L, 5L), repo.PendingQuickHashCount(new Dictionary<long, string>(), scope));   // つながっていなければ未接続側に数える
        Assert.Equal(0, repo.FileGroups(new DupFilter { Scope = scope }).TotalGroups);              // 計算前は見つからない
        Assert.Equal(2, repo.PendingQuickHash(Online, 1, scope, insideOnly: true).Count);   // 中どうしで同じサイズは y と y_copy だけ
        new HashRunner(repo).RunQuick(repo.PendingQuickHash(Online));

        Assert.Equal(3, repo.FileGroups(DupFilter.None).TotalGroups);
        var scoped = repo.FileGroups(new DupFilter { Scope = scope });
        Assert.Equal(2, scoped.TotalGroups);      // p1（A と B）と p2（写真と作業）
        Assert.Equal(300_000 + 100_000 * 2, scoped.Wasted);

        var inside = repo.FileGroups(new DupFilter { Scope = scope, InsideOnly = true });
        var g = Assert.Single(inside.Groups);     // 写真の中どうしは p2 だけ
        Assert.Equal(2, g.Count);
        Assert.Equal(2, repo.GroupMembers(g.Size, g.QuickHash, scope, insideOnly: true).Count);
        // 範囲の外も含めるときは、範囲の中のものが先に並ぶ
        var members = repo.GroupMembers(g.Size, g.QuickHash, scope);
        Assert.Equal(3, members.Count);
        Assert.Equal("作業", members[^1].DirRel);

        Assert.Equal(2, repo.FileGroups(new DupFilter { Text = "作業" }).TotalGroups);         // p2, p3
        Assert.Equal(2, repo.FileGroups(new DupFilter { Text = "w2 or sub" }).TotalGroups);   // OR: p3, p2
        Assert.Equal(1, repo.FileGroups(new DupFilter { Text = "bk x.jpg" }).TotalGroups);    // AND: bk\x.jpg
        Assert.Equal(1, repo.FileGroups(new DupFilter { MinSize = 200_000 }).TotalGroups);
        Assert.Equal(1, repo.FileGroups(new DupFilter { Spread = 1 }).TotalGroups);           // p2 は A の中だけ
        Assert.Equal(2, repo.FileGroups(new DupFilter { Spread = 2 }).TotalGroups);
        Assert.Equal(0, repo.FileGroups(new DupFilter { Status = 1 }).TotalGroups);           // 全体ハッシュはまだ
        Assert.Equal(3, repo.FileGroups(new DupFilter { Status = 2 }).TotalGroups);

        // バックアップ無し: 写真の中で B に無いのは y と y_copy
        var u = Assert.Single(repo.UniqueSummaries(new DupFilter { Scope = scope }));
        Assert.Equal(2, u.UniqueCount);
        Assert.Equal(3, u.TotalCount);
        Assert.Equal(2, repo.UniqueFiles(_idA, new DupFilter { Scope = scope }).Count);
        Assert.Single(repo.UniqueFiles(_idA, new DupFilter { Scope = scope, Text = "sub" }));
    }

    /// <summary>フォルダの重複は、範囲の中のものと、範囲を含む丸ごとコピーの外側が出る。</summary>
    [Fact]
    public void FolderGroups_WithScope()
    {
        Write(_volA, @"photo\2024\a.jpg", Bytes(1000, 21));
        Write(_volA, @"photo\2024\b.jpg", Bytes(2000, 22));
        Write(_volB, @"copy\2024\a.jpg", Bytes(1000, 21));
        Write(_volB, @"copy\2024\b.jpg", Bytes(2000, 22));
        Write(_volA, @"other\c.jpg", Bytes(5000, 23));
        Write(_volB, @"other2\c.jpg", Bytes(5000, 23));
        ScanAll();

        var repo = new DuplicateRepository(_db);
        Assert.Equal(2, repo.FolderGroups(DupFilter.None).Count);   // photo≡copy（内側の 2024 は省く）と other≡other2
        // photo\2024 を範囲にすると、それを含む photo のまとまりが出る
        var g = Assert.Single(repo.FolderGroups(new DupFilter { Scope = new DupScope(_idA, @"photo\2024", "") }));
        Assert.Equal(2, g.Count);
        Assert.Single(repo.FolderGroups(new DupFilter { Scope = new DupScope(_idA, "other", "") }));
        Assert.Empty(repo.FolderGroups(new DupFilter { Scope = new DupScope(_idA, "photo", ""), InsideOnly = true }));
        Assert.Single(repo.FolderGroups(new DupFilter { Text = "other2" }));
        Assert.Single(repo.FolderGroups(new DupFilter { MinSize = 3001 }));   // photo（3000）は外れ、other（5000）だけ
    }

    public void Dispose()
    {
        _db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_base, true); } catch { }
    }
}
