using System.Runtime.InteropServices;

namespace HddLib.Core.Volumes;

/// <summary>ネットワーク上の PC・NAS の共有フォルダ。</summary>
public sealed record NetShare(string Host, string Name, string? Remark)
{
    public string UncPath => $@"\\{Host}\{Name}";
}

/// <summary>PC・NAS の共有フォルダの一覧を取る（NetShareEnum）。資格情報は Windows に保存済みのものを使う。</summary>
public static class NetShares
{
    private const int MAX_PREFERRED_LENGTH = -1;
    private const int NERR_Success = 0;
    private const int ERROR_MORE_DATA = 234;
    private const uint STYPE_MASK = 0x000000FF;
    private const uint STYPE_DISKTREE = 0;
    private const uint STYPE_SPECIAL = 0x80000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHARE_INFO_1
    {
        public string shi1_netname;
        public uint shi1_type;
        public string shi1_remark;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareEnum(string serverName, int level, out IntPtr bufPtr, int prefMaxLen,
        out int entriesRead, out int totalEntries, ref int resumeHandle);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    /// <summary>
    /// ファイル共有（ディスク）だけを返す。<paramref name="includeHidden"/> が false なら、隠し共有・管理共有（末尾が $ のもの）は除く。
    /// ADMIN$・IPC$・print$ はファイルの置き場所ではないので常に除く。
    /// 調べられなければ例外（PC の電源が切れている、名前が違う、アクセス権が無い など）。
    /// </summary>
    public static IReadOnlyList<NetShare> List(string host, bool includeHidden = false)
    {
        host = host.Trim().TrimStart('\\');
        if (host.Length == 0) throw new ArgumentException("PC 名を入れてください");
        int resume = 0;
        int rc = NetShareEnum(@"\\" + host, 1, out var buf, MAX_PREFERRED_LENGTH, out var read, out _, ref resume);
        if (rc != NERR_Success && rc != ERROR_MORE_DATA)
            throw new IOException($"{host} の共有を調べられませんでした（{Describe(rc)}）");
        try
        {
            var list = new List<NetShare>();
            var size = Marshal.SizeOf<SHARE_INFO_1>();
            for (int i = 0; i < read; i++)
            {
                var info = Marshal.PtrToStructure<SHARE_INFO_1>(buf + i * size);
                if ((info.shi1_type & STYPE_MASK) != STYPE_DISKTREE) continue;
                var name = info.shi1_netname;
                if (name.Equals("ADMIN$", StringComparison.OrdinalIgnoreCase) || name.Equals("print$", StringComparison.OrdinalIgnoreCase)) continue;
                if (!includeHidden && ((info.shi1_type & STYPE_SPECIAL) != 0 || name.EndsWith('$'))) continue;
                list.Add(new NetShare(host, info.shi1_netname, string.IsNullOrWhiteSpace(info.shi1_remark) ? null : info.shi1_remark));
            }
            return list.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        finally
        {
            if (buf != IntPtr.Zero) NetApiBufferFree(buf);
        }
    }

    /// <summary>共有名を手で入れたとき（一覧に出ない隠し共有など）に、つながるか確かめる。</summary>
    public static bool Exists(string host, string share)
    {
        host = host.Trim().TrimStart('\\');
        share = share.Trim().Trim('\\');
        if (host.Length == 0 || share.Length == 0) return false;
        try { return Directory.Exists($@"\\{host}\{share}\"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string Describe(int rc) => rc switch
    {
        5 => "アクセスが拒否されました。エクスプローラーで一度開いて資格情報を保存してください",
        53 => "ネットワーク パスが見つかりません。PC 名と電源を確認してください",
        1219 => "別の資格情報で接続済みです",
        2114 => "サーバーのサービスが動いていません",
        _ => $"エラー {rc}",
    };
}
