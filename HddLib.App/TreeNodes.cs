using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using HddLib.Core.Volumes;
using HddLib.Data;

namespace HddLib.App;

/// <summary>ツリーの表示設定（並べ方・古い調査の警告日数）。</summary>
public static class TreeOptions
{
    public static bool SortBySize { get; set; }
    public static int StaleDays { get; set; } = 180;

    public static bool IsStale(string? lastScannedUtc)
    {
        if (lastScannedUtc == null) return true;
        return DateTime.TryParse(lastScannedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
               && DateTime.UtcNow - t > TimeSpan.FromDays(StaleDays);
    }
}

/// <summary>左のツリーの1項目。子は開いたときに DB から読む。</summary>
public abstract partial class TreeNode : ObservableObject
{
    private static readonly TreeNode Placeholder = new PlaceholderNode();
    private bool _loaded;

    protected TreeNode(bool hasChildren)
    {
        if (hasChildren) Children.Add(Placeholder);
        else _loaded = true;
    }

    public ObservableCollection<TreeNode> Children { get; } = new();

    public abstract string Name { get; }
    public virtual string Icon => "📁";
    public virtual string Detail => "";
    public virtual string ToolTip => Name;
    /// <summary>接続中なら true（ボリューム以下）。グループは null。</summary>
    public virtual bool? IsOnline => null;
    /// <summary>最終調査日が古い（警告色で表示）。</summary>
    public virtual bool IsStale => false;
    /// <summary>並べ替え用の大きさ。</summary>
    public virtual long SortSize => 0;
    public TreeNode? Parent { get; protected init; }

    [ObservableProperty] private bool isExpanded;
    [ObservableProperty] private bool isSelected;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value) EnsureLoaded();
    }

    public void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        Children.Clear();
        foreach (var c in Sort(LoadChildren())) Children.Add(c);
    }

    protected static IEnumerable<TreeNode> Sort(IEnumerable<TreeNode> nodes)
        => TreeOptions.SortBySize
            ? nodes.OrderByDescending(n => n.SortSize).ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase)
            : nodes.OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase);

    protected virtual IEnumerable<TreeNode> LoadChildren() => Array.Empty<TreeNode>();

    private sealed class PlaceholderNode : TreeNode
    {
        public PlaceholderNode() : base(false) { }
        public override string Name => "読み込み中…";
    }
}

/// <summary>PC・NAS、または「外付けHDD」「未登録のドライブ」のまとまり。</summary>
public sealed class GroupNode : TreeNode
{
    private readonly string _name;
    private readonly string _icon;
    private readonly string? _detail;

    public GroupNode(string name, string icon, IEnumerable<TreeNode> children, string? detail = null) : base(false)
    {
        _name = name;
        _icon = icon;
        _detail = detail;
        foreach (var v in Sort(children)) Children.Add(v);
        IsExpanded = true;
    }

    public override string Name => _name;
    public override string Icon => _icon;
    public override long SortSize => Children.Sum(c => c.SortSize);
    public override string Detail => _detail ?? VolumeRepository.FormatSize(SortSize);
}

/// <summary>ボリューム（ドライブ・共有）。</summary>
public sealed class VolumeNode : TreeNode
{
    private readonly SearchRepository _search;
    private readonly DirNode? _root;

    public VolumeNode(VolumeRecord volume, SearchRepository search) : base(true)
    {
        Volume = volume;
        _search = search;
        _root = search.RootDir(volume.Id);
        IsOnlineNow = CheckOnline(volume);
    }

    public VolumeRecord Volume { get; }
    public bool IsOnlineNow { get; }
    public long TotalSize => _root?.TotalSize ?? 0;
    public long FileCount => _root?.FileCount ?? 0;
    public DirNode? RootDir => _root;

    public override string Name => Volume.DisplayName;
    public override string Icon => Volume.Kind switch
    {
        MediaKind.Network => "🗄",
        MediaKind.External => "🔌",
        _ => "💽",
    };
    public override bool? IsOnline => IsOnlineNow;
    public override bool IsStale => TreeOptions.IsStale(Volume.LastScannedAt);
    public override long SortSize => TotalSize;
    public override string Detail => $"{VolumeRepository.FormatSize(TotalSize)}  {FileCount:N0} 件";
    public override string ToolTip =>
        $"{Volume.DisplayName}\n{(IsOnlineNow ? "接続中: " + Volume.LastMount : "未接続（最後の場所: " + Volume.LastMount + "）")}\n" +
        $"最終調査日: {UtcTextToLocalConverter.Format(Volume.LastScannedAt)}" +
        (IsStale ? $"（{TreeOptions.StaleDays} 日以上前）" : "") +
        (Volume.LocationNote is { Length: > 0 } n ? $"\n保管場所: {n}" : "");

    protected override IEnumerable<TreeNode> LoadChildren()
        => _root == null ? Array.Empty<TreeNode>() : _search.ChildDirs(_root.Id).Select(d => new FolderNode(d, this, this, _search));

    private static bool CheckOnline(VolumeRecord v) => VolumeRepository.IsOnline(v);
}

/// <summary>フォルダ。</summary>
public sealed class FolderNode : TreeNode
{
    private readonly SearchRepository _search;

    public FolderNode(DirNode dir, VolumeNode volume, TreeNode parent, SearchRepository search) : base(true)
    {
        Dir = dir;
        VolumeNode = volume;
        Parent = parent;
        _search = search;
    }

    public DirNode Dir { get; }
    public VolumeNode VolumeNode { get; }

    public override string Name => Dir.Name;
    public override bool? IsOnline => VolumeNode.IsOnlineNow;
    public override bool IsStale => TreeOptions.IsStale(Dir.LastScannedAt);
    public override long SortSize => Dir.TotalSize;
    public override string Detail => VolumeRepository.FormatSize(Dir.TotalSize);
    public override string ToolTip => $"{Dir.RelPath}\n{Dir.FileCount:N0} 件  最終調査日: {UtcTextToLocalConverter.Format(Dir.LastScannedAt)}";

    public string? FullPath => VolumeNode.Volume.LastMount is { } m ? Path.Combine(m, Dir.RelPath) : null;

    protected override IEnumerable<TreeNode> LoadChildren() => _search.ChildDirs(Dir.Id).Select(d => new FolderNode(d, VolumeNode, this, _search));
}

/// <summary>つながっているが、まだ登録していないドライブ。</summary>
public sealed class NewDriveNode : TreeNode
{
    public NewDriveNode(VolumeProbe probe) : base(false) => Probe = probe;

    public VolumeProbe Probe { get; }
    public override string Name => $"{Probe.RootPath.TrimEnd('\\')} {Probe.Label}".Trim();
    public override string Icon => "➕";
    public override bool? IsOnline => true;
    public override string Detail => Probe.TotalBytes is long t ? $"{VolumeRepository.FormatSize(t)}  未登録" : "未登録";
    public override string ToolTip => $"{Probe.RootPath}\n{Probe.FileSystem} {Probe.DiskModel}\n右クリック →「登録してスキャン」で追加します";
}
