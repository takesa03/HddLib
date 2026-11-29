
namespace HddLib.Data;

/// <summary>重複画面の「フォルダ別に見る」のツリーの1つのフォルダ。数は配下すべての合計。</summary>
public sealed class CopyTreeNode
{
    public CopyTreeNode(long dirId, string relPath, string name)
    {
        DirId = dirId;
        RelPath = relPath;
        Name = name;
    }

    public long DirId { get; }
    public string RelPath { get; }
    public string Name { get; }
    public List<CopyTreeNode> Children { get; } = new();
    public bool IsExpanded { get; set; }
    public bool IsSelected { get; set; }

    /// <summary>rel のフォルダを探す（途中のフォルダは開いておく）。</summary>
    public CopyTreeNode? Find(string rel)
    {
        if (RelPath.Equals(rel, StringComparison.OrdinalIgnoreCase)) return this;
        foreach (var c in Children)
            if (c.RelPath.Length == 0 || rel.StartsWith(c.RelPath + "\\", StringComparison.OrdinalIgnoreCase) || rel.Equals(c.RelPath, StringComparison.OrdinalIgnoreCase))
                if (c.Find(rel) is { } hit) { IsExpanded = true; return hit; }
        return null;
    }

    public long Files { get; private set; }
    public long OtherVolume { get; private set; }
    public long SameVolumeOnly { get; private set; }
    public long Pending { get; private set; }
    public long NoCopy => Files - OtherVolume - SameVolumeOnly - Pending;

    public string CountText => $"{Files:N0}";
    public string NoCopyText => NoCopy > 0 ? $"コピー無し {NoCopy:N0}" : "";
    public string SameVolumeText => SameVolumeOnly > 0 ? $"同ボリュームのみ {SameVolumeOnly:N0}" : "";
    public string PendingText => Pending > 0 ? $"未計算 {Pending:N0}" : "";
    /// <summary>すべて別のボリュームにコピーがある。</summary>
    public bool AllBackedUp => Files > 0 && OtherVolume == Files;

    public string ToolTip =>
        $"{(RelPath.Length == 0 ? "（ボリュームのルート）" : RelPath)}\n" +
        $"ファイル {Files:N0}（下のフォルダを含む）\n" +
        $"別ボリュームにコピーあり {OtherVolume:N0}\n同じボリューム内だけにコピー {SameVolumeOnly:N0}\n" +
        $"コピー無し {NoCopy:N0}\n部分ハッシュ未計算で比べられない {Pending:N0}";

    private void Add(long files, long other, long same, long pending)
    {
        Files += files;
        OtherVolume += other;
        SameVolumeOnly += same;
        Pending += pending;
    }

    /// <summary>
    /// 範囲のフォルダを根にしてツリーを作る。ファイルが1つも無い枝は省く。
    /// 範囲のフォルダが見つからなければ null。
    /// </summary>
    public static CopyTreeNode? Build(DupScope scope, IReadOnlyList<ScopeDir> dirs, IReadOnlyList<DirCopyStat> stats, string rootName)
    {
        var byPath = new Dictionary<string, CopyTreeNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in dirs)
            byPath[d.RelPath] = new CopyTreeNode(d.DirId, d.RelPath, d.RelPath.Equals(scope.RelPath, StringComparison.OrdinalIgnoreCase) ? rootName : d.Name);
        if (!byPath.TryGetValue(scope.RelPath, out var root)) return null;

        var byId = byPath.Values.ToDictionary(n => n.DirId);
        foreach (var s in stats)
            if (byId.TryGetValue(s.DirId, out var n)) n.Add(s.Files, s.OtherVolume, s.SameVolumeOnly, s.Pending);

        // 深いものから順に、親に足していく
        foreach (var n in byPath.Values.Where(n => n != root).OrderByDescending(n => n.RelPath.Count(c => c == '\\')))
        {
            var cut = n.RelPath.LastIndexOf('\\');
            var parentPath = cut < 0 ? "" : n.RelPath[..cut];
            if (!byPath.TryGetValue(parentPath, out var parent)) continue;
            parent.Add(n.Files, n.OtherVolume, n.SameVolumeOnly, n.Pending);
            if (n.Files > 0) parent.Children.Add(n);
        }
        foreach (var n in byPath.Values) n.Children.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
        root.IsExpanded = true;
        return root;
    }
}
