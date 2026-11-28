using System.Text;
using static HddLib.Core.Volumes.NativeMethods;

namespace HddLib.Core.Volumes;

/// <summary>
/// パスからボリュームを特定し、シリアル番号・種類などを調べる。
/// 割り当てたネットワークドライブ（L: など）は UNC（\\host\share）に直して扱う。
/// </summary>
public static class VolumeIdentifier
{
    /// <summary>パスをボリュームのルートと相対パスに分ける。</summary>
    public static VolumeLocation Locate(string path)
    {
        var full = Path.GetFullPath(path);
        full = ToUncIfMapped(full);

        string root;
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // \\host\share\... → \\host\share\
            var parts = full.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) throw new ArgumentException($"共有名がありません: {path}");
            root = $@"\\{parts[0]}\{parts[1]}\";
        }
        else
        {
            var sb = new StringBuilder(1024);
            root = GetVolumePathNameW(full, sb, sb.Capacity) ? sb.ToString() : Path.GetPathRoot(full)!;
            if (!root.EndsWith('\\')) root += '\\';
        }

        var rel = full.Length > root.Length ? full[root.Length..] : "";
        if (full.Length < root.Length && !full.Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"ボリュームのルートを決められません: {path}");
        return new VolumeLocation(root, rel.Trim('\\'));
    }

    /// <summary>割り当て済みのネットワークドライブなら UNC に直す。そうでなければそのまま返す。</summary>
    public static string ToUncIfMapped(string fullPath)
    {
        if (fullPath.Length < 2 || fullPath[1] != ':') return fullPath;
        var drive = fullPath[..2];
        var sb = new StringBuilder(512);
        int len = sb.Capacity;
        if (WNetGetConnectionW(drive, sb, ref len) != 0) return fullPath;
        var unc = sb.ToString().TrimEnd('\\');
        var rest = fullPath.Length > 2 ? fullPath[2..].TrimStart('\\') : "";
        return rest.Length == 0 ? unc + @"\" : unc + @"\" + rest;
    }

    /// <summary>ボリュームのシリアル番号だけを調べる（接続確認用。軽い）。取れなければ null。</summary>
    public static uint? TryGetSerial(string rootPath)
    {
        if (!rootPath.EndsWith('\\')) rootPath += '\\';
        return GetVolumeInformationW(rootPath, null, 0, out var sn, out _, out _, null, 0) ? sn : null;
    }

    /// <summary>ボリュームの情報を調べる。ルートにアクセスできなければ例外。</summary>
    public static VolumeProbe Probe(string rootPath)
    {
        if (!rootPath.EndsWith('\\')) rootPath += '\\';
        if (!Directory.Exists(rootPath)) throw new DirectoryNotFoundException($"{rootPath} にアクセスできません");

        bool isNetwork = rootPath.StartsWith(@"\\", StringComparison.Ordinal);

        var label = new StringBuilder(261);
        var fs = new StringBuilder(261);
        uint? serial = null;
        if (GetVolumeInformationW(rootPath, label, label.Capacity, out var sn, out _, out _, fs, fs.Capacity))
            serial = sn;

        long? total = null, free = null;
        if (GetDiskFreeSpaceExW(rootPath, out var avail, out var tot, out _))
        {
            total = (long)tot;
            free = (long)avail;
        }

        MediaKind kind;
        string? model = null;
        string? host;
        if (isNetwork)
        {
            kind = MediaKind.Network;
            host = rootPath.TrimStart('\\').Split('\\')[0];
        }
        else
        {
            (kind, model) = QueryLocalDisk(rootPath);
            host = kind == MediaKind.External ? null : Environment.MachineName;
        }

        var sysRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        bool isSystem = !isNetwork && sysRoot != null && rootPath.Equals(sysRoot, StringComparison.OrdinalIgnoreCase);

        return new VolumeProbe
        {
            RootPath = rootPath,
            Label = label.Length > 0 ? label.ToString() : null,
            FileSystem = fs.Length > 0 ? fs.ToString() : null,
            Serial = serial,
            TotalBytes = total,
            FreeBytes = free,
            Kind = kind,
            DiskModel = model,
            HostName = host,
            IsSystemDrive = isSystem,
            IdFileUid = IdFile.TryRead(rootPath)?.Uid,
        };
    }

    /// <summary>ローカルディスクの接続方式（USB 等なら外付け）と製品名を調べる。</summary>
    private static (MediaKind Kind, string? Model) QueryLocalDisk(string rootPath)
    {
        var driveType = new DriveInfo(rootPath).DriveType;
        var fallback = driveType switch
        {
            DriveType.Removable => MediaKind.External,
            DriveType.Fixed => MediaKind.Fixed,
            DriveType.Network => MediaKind.Network,
            _ => MediaKind.Unknown,
        };
        if (rootPath.Length < 2 || rootPath[1] != ':') return (fallback, null);   // マウントフォルダ等

        try
        {
            using var h = CreateFileW($@"\\.\{rootPath[0]}:", 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) return (fallback, null);
            var q = new StoragePropertyQuery();
            var buf = new byte[1024];
            if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, ref q, System.Runtime.InteropServices.Marshal.SizeOf<StoragePropertyQuery>(),
                    buf, buf.Length, out var got, IntPtr.Zero) || got < 32)
                return (fallback, null);

            // STORAGE_DEVICE_DESCRIPTOR: 12 VendorIdOffset, 16 ProductIdOffset, 28 BusType
            int vendorOff = BitConverter.ToInt32(buf, 12);
            int productOff = BitConverter.ToInt32(buf, 16);
            int bus = BitConverter.ToInt32(buf, 28);
            string model = $"{ReadAnsi(buf, vendorOff, got)} {ReadAnsi(buf, productOff, got)}".Trim();
            bool external = bus is BusTypeUsb or BusType1394 or BusTypeSd or BusTypeMmc || driveType == DriveType.Removable;
            return (external ? MediaKind.External : MediaKind.Fixed, model.Length > 0 ? model : null);
        }
        catch
        {
            return (fallback, null);
        }
    }

    private static string ReadAnsi(byte[] buf, int offset, int limit)
    {
        if (offset <= 0 || offset >= limit) return "";
        int end = offset;
        while (end < limit && buf[end] != 0) end++;
        return Encoding.ASCII.GetString(buf, offset, end - offset).Trim();
    }
}
