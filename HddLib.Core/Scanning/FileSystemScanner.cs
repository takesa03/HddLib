using System.Diagnostics;
using System.IO.Enumeration;

namespace HddLib.Core.Scanning;

/// <summary>見つけた管理対象ファイル。</summary>
/// <param name="DirRel">フォルダの相対パス（ボリュームのルートから、先頭の \ なし）</param>
/// <param name="Mtime">更新日時（UTC の FILETIME）</param>
/// <param name="Ctime">作成日時（UTC の FILETIME）</param>
public readonly record struct ScannedFile(string DirRel, string Name, string Ext, long Size, long Mtime, long Ctime, int Attributes);

/// <summary>スキャン結果の受け取り先（DB への書き込みなど）。</summary>
public interface IScanSink
{
    /// <summary>調べたフォルダ（除外されず中を調べたもの）。スキャン開始フォルダ自身も含む。</summary>
    void OnDirectory(string relPath);
    void OnFile(in ScannedFile file);
    /// <summary>管理対象外の拡張子のファイル（集計用）。拡張子なしは空文字。</summary>
    void OnOtherExtension(string ext, long size);
    /// <summary>アクセスできずに飛ばしたフォルダ。</summary>
    void OnError(string relPath, string message);
}

public sealed record ScanProgress(long Files, long Bytes, long Directories, long Errors, string CurrentDir, TimeSpan Elapsed);

public sealed record ScanSummary(long Files, long Bytes, long Directories, long OtherFiles, long Errors, TimeSpan Elapsed, bool Cancelled);

public sealed class ScanOptions
{
    public ExcludeRuleSet Rules { get; init; } = ExcludeRuleSet.Empty;
    public ExtensionFilter Extensions { get; init; } = ExtensionFilter.All;
    public bool SkipHiddenFiles { get; init; }
}

/// <summary>
/// フォルダを辿って管理対象のファイルを集める。
/// <see cref="FileSystemEnumerable{TResult}"/> で FindFirstFile の結果をそのまま使うので、ファイルごとの追加の問い合わせはない。
/// ジャンクション・シンボリックリンクは辿らない（クラウド同期のプレースホルダのフォルダは辿る）。ファイルの中身は読まない。
/// </summary>
public sealed class FileSystemScanner
{
    // クラウド同期（OneDrive 等）のプレースホルダに付く属性
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes Pinned = (FileAttributes)0x00080000;
    private const FileAttributes Unpinned = (FileAttributes)0x00100000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes CloudMask = RecallOnOpen | Pinned | Unpinned | RecallOnDataAccess | FileAttributes.Offline;

    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    private readonly record struct Entry(string Name, FileAttributes Attributes, long Length, long Mtime, long Ctime, bool IsDirectory);

    /// <summary>
    /// <paramref name="volumeRoot"/> の下の <paramref name="startRel"/> から調べる。
    /// 開始フォルダ自身は除外ルールに当たっても調べる（ユーザーが明示的に選んだため）。
    /// </summary>
    public ScanSummary Scan(string volumeRoot, string startRel, ScanOptions options, IScanSink sink,
        IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;
        long files = 0, bytes = 0, dirs = 0, others = 0, errors = 0;
        bool cancelled = false;

        var stack = new Stack<(string Rel, bool Excluded)>();
        stack.Push((startRel.Trim('\\'), false));

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
        };

        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested) { cancelled = true; break; }

            var (rel, excluded) = stack.Pop();
            var full = rel.Length == 0 ? volumeRoot : Path.Combine(volumeRoot, rel);

            List<Entry> entries;
            try
            {
                entries = new FileSystemEnumerable<Entry>(full, ToEntry, enumOptions).ToList();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                errors++;
                sink.OnError(rel, Describe(ex));
                continue;
            }

            if (!excluded)
            {
                dirs++;
                sink.OnDirectory(rel);
            }

            // サブフォルダは名前の逆順に積んで、名前順に辿る
            var subdirs = new List<(string, bool)>();
            foreach (var e in entries)
            {
                var childRel = rel.Length == 0 ? e.Name : rel + "\\" + e.Name;
                if (e.IsDirectory)
                {
                    if ((e.Attributes & FileAttributes.ReparsePoint) != 0 && (e.Attributes & CloudMask) == 0)
                        continue;   // ジャンクション・シンボリックリンク
                    var d = options.Rules.EvaluateDir(childRel, e.Name, excluded);
                    if (d != DirDecision.Skip) subdirs.Add((childRel, d == DirDecision.TraverseOnly));
                    continue;
                }

                if (options.Rules.IsFileExcluded(childRel, e.Name, excluded)) continue;
                if (options.SkipHiddenFiles && (e.Attributes & FileAttributes.Hidden) != 0) continue;

                var ext = ExtensionFilter.ExtensionOf(e.Name);
                if (!options.Extensions.IsTarget(ext))
                {
                    others++;
                    sink.OnOtherExtension(ext, e.Length);
                    continue;
                }

                files++;
                bytes += e.Length;
                sink.OnFile(new ScannedFile(rel, e.Name, ext, e.Length, e.Mtime, e.Ctime, (int)e.Attributes));
            }

            subdirs.Sort((a, b) => string.Compare(b.Item1, a.Item1, StringComparison.OrdinalIgnoreCase));
            foreach (var s in subdirs) stack.Push(s);

            if (progress != null && sw.Elapsed - lastReport >= ProgressInterval)
            {
                lastReport = sw.Elapsed;
                progress.Report(new ScanProgress(files, bytes, dirs, errors, rel, sw.Elapsed));
            }
        }

        progress?.Report(new ScanProgress(files, bytes, dirs, errors, "", sw.Elapsed));
        return new ScanSummary(files, bytes, dirs, others, errors, sw.Elapsed, cancelled);
    }

    private static Entry ToEntry(ref FileSystemEntry e)
        => new(e.FileName.ToString(), e.Attributes, e.IsDirectory ? 0 : e.Length,
               SafeFileTime(e.LastWriteTimeUtc), SafeFileTime(e.CreationTimeUtc), e.IsDirectory);

    private static long SafeFileTime(DateTimeOffset t)
    {
        try { return t.UtcDateTime.ToFileTimeUtc(); }
        catch (ArgumentOutOfRangeException) { return 0; }   // 1601年より前（壊れたタイムスタンプ）
    }

    private static string Describe(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "アクセス拒否: " + ex.Message,
        PathTooLongException => "パスが長すぎる: " + ex.Message,
        DirectoryNotFoundException => "見つからない: " + ex.Message,
        _ => "I/O エラー: " + ex.Message,
    };
}
