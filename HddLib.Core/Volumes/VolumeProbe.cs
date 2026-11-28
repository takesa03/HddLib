namespace HddLib.Core.Volumes;

/// <summary>ボリュームの種類。</summary>
public enum MediaKind
{
    Unknown,
    /// <summary>内蔵ドライブ</summary>
    Fixed,
    /// <summary>USB 等で接続した外付けドライブ（つなぐPCが変わり得る）</summary>
    External,
    /// <summary>ネットワーク共有（NAS・他PC）</summary>
    Network,
}

/// <summary>ボリュームをどの方法で見分けているか。</summary>
public enum IdMethod
{
    /// <summary>スキャンルートの最上位に置いた .hddlib_id の UUID</summary>
    IdFile,
    /// <summary>シリアル番号・ファイルシステム・容量の組み合わせ（ID ファイルを書けないローカルドライブ）</summary>
    Fingerprint,
    /// <summary>UNC パス（ID ファイルを書けないネットワーク共有）</summary>
    Unc,
}

/// <summary>接続中のボリュームを調べた結果。</summary>
public sealed record VolumeProbe
{
    /// <summary>ボリュームのルート。ローカルは <c>E:\</c>、ネットワークは <c>\\host\share\</c>。</summary>
    public required string RootPath { get; init; }
    public string? Label { get; init; }
    public string? FileSystem { get; init; }
    public uint? Serial { get; init; }
    public long? TotalBytes { get; init; }
    public long? FreeBytes { get; init; }
    public MediaKind Kind { get; init; }
    public string? DiskModel { get; init; }
    /// <summary>所属するホスト名。内蔵ドライブはこのPC、ネットワークはサーバー名、外付けは null。</summary>
    public string? HostName { get; init; }
    /// <summary>Windows が入っているドライブか（スキャン対象の既定をユーザーフォルダにする）。</summary>
    public bool IsSystemDrive { get; init; }
    /// <summary>ID ファイルから読んだ UUID（無ければ null）。</summary>
    public string? IdFileUid { get; init; }

    /// <summary>ID ファイルを使わないときの識別子。</summary>
    public string FallbackUid => Kind == MediaKind.Network
        ? "unc:" + RootPath.TrimEnd('\\').ToLowerInvariant()
        : $"fp:{Serial:X8}:{FileSystem}:{TotalBytes}";

    public IdMethod FallbackMethod => Kind == MediaKind.Network ? IdMethod.Unc : IdMethod.Fingerprint;
}

/// <summary>パスをボリュームのルートと相対パスに分けたもの。</summary>
public sealed record VolumeLocation(string RootPath, string RelPath)
{
    /// <summary>ルートと相対パスをつないだフルパス。</summary>
    public string FullPath => RelPath.Length == 0 ? RootPath : Path.Combine(RootPath, RelPath);
}
