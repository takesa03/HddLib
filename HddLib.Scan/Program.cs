using System.Globalization;
using System.Text;
using HddLib.Core;
using HddLib.Core.Settings;
using HddLib.Data;

namespace HddLib.Scan;

/// <summary>
/// hddscan: HddLib のコマンドライン版。他PCでのスキャンや、動作確認・自動化に使う。
/// </summary>
internal static class Program
{
    private const string Usage = """
        hddscan - HddLib のカタログを作る・調べる

        使い方:
          hddscan scan <パス> [--name 表示名] [--no-idfile]
              ボリュームを登録してスキャンする。ドライブのルート（E:\ や \\NAS\share）ならスキャン対象フォルダすべて、
              それより下のフォルダならそのフォルダだけを調べ直す。
          hddscan register <パス> [--name 表示名] [--no-idfile]   登録だけする
          hddscan volumes                                         登録済みのボリューム一覧
          hddscan roots <パス>                                    スキャン対象フォルダの一覧
          hddscan root-add <フォルダ>                              スキャン対象フォルダを追加
          hddscan root-remove <フォルダ>                           スキャン対象フォルダを外す
          hddscan search <語...> [--limit N]                       ファイル名で探す
          hddscan exts [<パス>]                                    管理対象外の拡張子の集計
          hddscan errors                                          直近のスキャンで飛ばしたフォルダ
          hddscan hash [quick|full]                               重複の候補の部分ハッシュ（quick、既定）／上位の候補の全体ハッシュ（full）を計算
          hddscan dupes [files|folders] [--limit N]               重複の一覧（無駄な容量の大きい順）
          hddscan unique                                          他のボリュームに同じものが無いファイルの集計
          hddscan export [ファイル]                                 カタログを .hddlib に書き出す（他PC → メインPC への受け渡し用）
          hddscan import <ファイル> [--force]                       .hddlib を取り込む（新しい調査のボリュームだけ置き換え。--force で常に置き換え）
          hddscan mounts                                          つながっているドライブを調べ、ドライブレターの変化を反映
          hddscan backup <保存先ファイル>                           DB をコピーする

        共通オプション:
          --data <フォルダ>   DB と設定の置き場所（既定: hddscan.exe と同じフォルダの Data\、環境変数 HDDLIB_DATA）
        """;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            return Run(args);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            Console.Error.WriteLine("エラー: " + ex.Message);
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        var a = new Args(args);
        if (a.Positional.Count == 0 || a.Flag("help") || a.Flag("h"))
        {
            Console.WriteLine(Usage);
            return a.Positional.Count == 0 ? 1 : 0;
        }

        var dataDir = a.Option("data") ?? AppPaths.DefaultDataDir();
        var settings = new SettingsStore(dataDir);
        using var db = CatalogDb.Open(AppPaths.CatalogPath(dataDir));
        var catalog = new CatalogScanner(db, settings);
        var cmd = a.Positional[0].ToLowerInvariant();
        var rest = a.Positional.Skip(1).ToList();

        switch (cmd)
        {
            case "scan": return Scan(catalog, Need(rest, "パス"), a);
            case "register": return Register(catalog, Need(rest, "パス"), a);
            case "volumes": return Volumes(catalog.Volumes);
            case "roots": return Roots(catalog, Need(rest, "パス"));
            case "root-add": return RootEdit(catalog, Need(rest, "フォルダ"), add: true);
            case "root-remove": return RootEdit(catalog, Need(rest, "フォルダ"), add: false);
            case "search": return Search(db, string.Join(' ', rest), int.Parse(a.Option("limit") ?? "100", CultureInfo.InvariantCulture));
            case "exts": return Exts(db, catalog, rest.FirstOrDefault());
            case "errors": return Errors(db);
            case "hash": return Hash(db, catalog, rest.FirstOrDefault());
            case "dupes": return Dupes(db, rest.FirstOrDefault(), int.Parse(a.Option("limit") ?? "30", CultureInfo.InvariantCulture));
            case "unique": return Unique(db);
            case "export":
            {
                var file = rest.FirstOrDefault() ?? Path.Combine(Environment.CurrentDirectory, CatalogExchange.DefaultExportName());
                new CatalogExchange(db).Export(file);
                Console.WriteLine($"書き出しました: {file}");
                Console.WriteLine("このファイルをメインの PC にコピーして、HddLib で取り込んでください（hddscan import でも可）。");
                return 0;
            }
            case "import": return Import(db, Need(rest, "取り込むファイル"), a.Flag("force"));
            case "mounts":
                var mr = catalog.Volumes.RefreshMounts();
                Console.WriteLine($"場所が変わったボリューム: {mr.Changed} 台");
                foreach (var u in mr.Unregistered) Console.WriteLine($"未登録のドライブ: {u.RootPath} {u.Label} {u.FileSystem}");
                return Volumes(catalog.Volumes);
            case "backup":
                db.BackupTo(Need(rest, "保存先ファイル"));
                Console.WriteLine($"DB をコピーしました: {rest[0]}");
                return 0;
            default:
                Console.Error.WriteLine($"不明なコマンド: {cmd}");
                Console.WriteLine(Usage);
                return 1;
        }
    }

    private static string Need(List<string> rest, string what)
        => rest.Count > 0 ? rest[0] : throw new ArgumentException($"{what}を指定してください");

    private static int Scan(CatalogScanner catalog, string path, Args a)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); Console.Error.WriteLine("\nキャンセルしています…"); };

        var lastLen = 0;
        var progress = new SyncProgress<(string Root, HddLib.Core.Scanning.ScanProgress P)>(x =>
        {
            var line = $"  {x.P.Files:N0} 件 {VolumeRepository.FormatSize(x.P.Bytes)}  フォルダ {x.P.Directories:N0}  {x.P.Elapsed:mm\\:ss}  {Trim(x.P.CurrentDir, 60)}";
            Console.Write("\r" + line.PadRight(lastLen));
            lastLen = line.Length;
        });

        var result = catalog.Scan(path, writeIdFile: !a.Flag("no-idfile"), displayName: a.Option("name"), progress: progress, ct: cts.Token);
        Console.Write("\r" + new string(' ', lastLen) + "\r");

        var v = result.Volume;
        Console.WriteLine($"{(result.IsNewVolume ? "新規登録" : "登録済み")}: {v.DisplayName}  [{MethodLabel(v)}]  {v.LastMount}");
        if (result.Warning != null) Console.WriteLine("注意: " + result.Warning);
        foreach (var r in result.Roots)
        {
            var name = r.RelPath.Length == 0 ? "(ドライブ全体)" : r.RelPath;
            if (r.Applied is { } ap)
                Console.WriteLine($"  {name}: 対象 {r.Summary.Files:N0} 件 {VolumeRepository.FormatSize(r.Summary.Bytes)}  " +
                                  $"追加 {ap.Added:N0} / 変更 {ap.Changed:N0} / 削除 {ap.Removed:N0} / 飛ばしたフォルダ {ap.Errors:N0}  " +
                                  $"対象外 {r.Summary.OtherFiles:N0} 件  {r.Summary.Elapsed.TotalSeconds:0.0} 秒");
            else
                Console.WriteLine($"  {name}: {r.Error}");
        }
        return result.Cancelled || result.Roots.Any(r => r.Error != null) ? 2 : 0;
    }

    private static int Register(CatalogScanner catalog, string path, Args a)
    {
        var m = catalog.Register(path, writeIdFile: !a.Flag("no-idfile"), displayName: a.Option("name"));
        Console.WriteLine($"{(m.IsNew ? "新規登録" : "登録済み")}: {m.Volume.DisplayName}  [{MethodLabel(m.Volume)}]  {m.Volume.Uid}");
        if (m.Warning != null) Console.WriteLine("注意: " + m.Warning);
        return 0;
    }

    private static int Volumes(VolumeRepository repo)
    {
        foreach (var v in repo.All())
        {
            Console.WriteLine($"{v.Id,3}  {v.DisplayName}");
            Console.WriteLine($"     種類: {v.Kind}  ホスト: {v.HostName ?? "(外付け)"}  最後の場所: {v.LastMount}  識別: {MethodLabel(v)}");
            Console.WriteLine($"     {v.Label} {v.FileSystem} {(v.TotalBytes is long t ? VolumeRepository.FormatSize(t) : "")} {v.DiskModel}");
            Console.WriteLine($"     登録日: {Local(v.RegisteredAt)}  最終調査日: {Local(v.LastScannedAt)}");
            foreach (var r in repo.Roots(v.Id))
                Console.WriteLine($"     スキャン対象: {(r.RelPath.Length == 0 ? "(ドライブ全体)" : r.RelPath)}{(r.Enabled ? "" : " (無効)")}  最終調査日: {Local(r.LastScannedAt)}");
        }
        return 0;
    }

    private static int Roots(CatalogScanner catalog, string path)
    {
        var m = catalog.Register(path, writeIdFile: false);
        foreach (var r in catalog.Volumes.Roots(m.Volume.Id))
            Console.WriteLine($"{(r.RelPath.Length == 0 ? "(ドライブ全体)" : r.RelPath)}{(r.Enabled ? "" : " (無効)")}  最終調査日: {Local(r.LastScannedAt)}");
        return 0;
    }

    private static int RootEdit(CatalogScanner catalog, string folder, bool add)
    {
        var loc = HddLib.Core.Volumes.VolumeIdentifier.Locate(folder);
        var m = catalog.Register(folder, writeIdFile: true);
        if (add)
        {
            catalog.Volumes.AddRoot(m.Volume.Id, loc.RelPath);
            Console.WriteLine($"スキャン対象に追加しました: {m.Volume.DisplayName} \\{loc.RelPath}");
        }
        else
        {
            Console.WriteLine(catalog.Volumes.RemoveRoot(m.Volume.Id, loc.RelPath)
                ? $"スキャン対象から外しました: {m.Volume.DisplayName} \\{loc.RelPath}"
                : "スキャン対象に登録されていません");
        }
        return 0;
    }

    private static int Search(CatalogDb db, string text, int limit)
    {
        var hits = new SearchRepository(db).SearchFiles(text, limit);
        foreach (var h in hits)
            Console.WriteLine($"{VolumeRepository.FormatSize(h.Size),10}  {h.MtimeUtc.ToLocalTime():yyyy/MM/dd HH:mm}  [{h.VolumeName}]  {h.FullPath}");
        Console.WriteLine($"{hits.Count:N0} 件{(hits.Count >= limit ? "（上限）" : "")}");
        return 0;
    }

    private static int Exts(CatalogDb db, CatalogScanner catalog, string? path)
    {
        long? vid = path != null ? catalog.Register(path, writeIdFile: false).Volume.Id : null;
        Console.WriteLine("管理対象外の拡張子（容量の多い順）:");
        foreach (var (ext, count, size) in new SearchRepository(db).OtherExtensions(vid))
            Console.WriteLine($"  {(ext.Length == 0 ? "(拡張子なし)" : ext),-16} {count,10:N0} 件  {VolumeRepository.FormatSize(size),10}");
        return 0;
    }

    private static int Errors(CatalogDb db)
    {
        using var cmd = db.Command("SELECT v.display_name, e.rel_path, e.message FROM scan_errors e JOIN volumes v ON v.id = e.volume_id ORDER BY v.display_name, e.rel_path");
        using var r = cmd.ExecuteReader();
        int n = 0;
        while (r.Read())
        {
            Console.WriteLine($"[{r.GetString(0)}] \\{r.GetString(1)}  {r.GetString(2)}");
            n++;
        }
        Console.WriteLine($"{n:N0} 件");
        return 0;
    }

    private static int Hash(CatalogDb db, CatalogScanner catalog, string? mode)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var repo = new DuplicateRepository(db);
        var online = catalog.Volumes.OnlineMounts();
        var runner = new HashRunner(repo);
        var progress = new SyncProgress<HashProgress>(p =>
            Console.Write($"\r  {p.Done:N0}/{p.Total:N0} 件  {VolumeRepository.FormatSize(p.Bytes)}/{VolumeRepository.FormatSize(p.TotalBytes)}  エラー {p.Errors}  {p.Elapsed:mm\\:ss}   "));
        if (mode == "full")
        {
            var groups = repo.FileGroups().Where(g => !g.Confirmed).Take(20).ToList();
            var targets = groups.SelectMany(g => repo.PendingFullHash(online, g.Size, g.QuickHash)).ToList();
            Console.WriteLine($"上位 {groups.Count} 件の候補の全体ハッシュ: {targets.Count:N0} ファイル {VolumeRepository.FormatSize(targets.Sum(t => t.Size))}");
            var r = runner.RunFull(targets, progress, cts.Token);
            Console.WriteLine($"\n完了: {r.Hashed:N0} 件  エラー {r.Errors}  {r.Elapsed.TotalSeconds:0.0} 秒{(r.Cancelled ? "（キャンセル）" : "")}");
        }
        else
        {
            var targets = repo.PendingQuickHash(online);
            Console.WriteLine($"部分ハッシュの計算対象: {targets.Count:N0} ファイル（接続中のボリューム {online.Count} 台）");
            var r = runner.RunQuick(targets, progress, cts.Token);
            Console.WriteLine($"\n完了: {r.Hashed:N0} 件  エラー {r.Errors}  {r.Elapsed.TotalSeconds:0.0} 秒{(r.Cancelled ? "（キャンセル）" : "")}");
        }
        var sum = repo.Summary(online);
        Console.WriteLine($"重複のまとまり {sum.Groups:N0} 件  無駄な容量 {VolumeRepository.FormatSize(sum.Wasted)}（同じボリューム内 {VolumeRepository.FormatSize(sum.SameVolumeWasted)}）  未接続で未計算 {sum.PendingOffline:N0} 件");
        return 0;
    }

    private static int Dupes(CatalogDb db, string? kind, int limit)
    {
        var repo = new DuplicateRepository(db);
        if (kind == "folders")
        {
            foreach (var g in repo.FolderGroups(limit))
            {
                Console.WriteLine($"{VolumeRepository.FormatSize(g.Wasted),10} 無駄  {g.Count} か所  {g.FileCount:N0} 件 {VolumeRepository.FormatSize(g.TotalSize)}  {g.Where}");
                foreach (var m in repo.FolderMembers(g.Signature)) Console.WriteLine($"             [{m.VolumeName}] {m.FullPath}");
            }
            return 0;
        }
        foreach (var g in repo.FileGroups(limit: limit))
        {
            Console.WriteLine($"{VolumeRepository.FormatSize(g.Wasted),10} 無駄  {g.Count} 個 × {VolumeRepository.FormatSize(g.Size)}  {g.Status}  {g.Where}");
            foreach (var m in repo.GroupMembers(g.Size, g.QuickHash)) Console.WriteLine($"             [{m.VolumeName}] {m.FullPath}");
        }
        return 0;
    }

    private static int Import(CatalogDb db, string file, bool force)
    {
        var ex = new CatalogExchange(db);
        foreach (var p in ex.Plan(file))
            Console.WriteLine($"  [{p.HostName ?? "外付け"}] {p.DisplayName}  {p.FileCount:N0} 件  調査日 {Local(p.SourceScannedAt)}（今の記録 {Local(p.CurrentScannedAt)}）→ {p.ActionText}");
        var r = ex.Import(file, force);
        Console.WriteLine($"取り込みました: 追加 {r.Added} / 置き換え {r.Replaced} / 取り込まない {r.Skipped}  ファイル {r.Files:N0} 件");
        return 0;
    }

    private static int Unique(CatalogDb db)
    {
        Console.WriteLine("他のボリュームに同じもの（名前とサイズ、または部分ハッシュ）が無いファイル:");
        foreach (var u in new DuplicateRepository(db).UniqueSummaries())
            Console.WriteLine($"  {u.VolumeName,-24} {u.UniqueCount,8:N0} / {u.TotalCount,8:N0} 件  {VolumeRepository.FormatSize(u.UniqueSize),10} / {VolumeRepository.FormatSize(u.TotalSize),10}  ({u.UniqueRatio:P0})");
        return 0;
    }

    private static string MethodLabel(VolumeRecord v) => v.IdMethod switch
    {
        HddLib.Core.Volumes.IdMethod.IdFile => "ID ファイル",
        HddLib.Core.Volumes.IdMethod.Fingerprint => "シリアル番号",
        _ => "UNC パス",
    };

    private static string Local(string? utc)
        => utc == null ? "-" : DateTime.Parse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal)
            .ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);

    private static string Trim(string s, int max) => s.Length <= max ? s : "…" + s[^(max - 1)..];

    /// <summary>呼んだスレッドでそのまま通知する IProgress（コンソールではスレッドの切り替えが要らない）。</summary>
    private sealed class SyncProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }

    private sealed class Args
    {
        private readonly Dictionary<string, string?> _opts = new(StringComparer.OrdinalIgnoreCase);

        public Args(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                var s = args[i];
                if (s.StartsWith("--", StringComparison.Ordinal) || (s.StartsWith('-') && s.Length == 2))
                {
                    var key = s.TrimStart('-');
                    bool takesValue = key is "name" or "data" or "limit";
                    _opts[key] = takesValue && i + 1 < args.Length ? args[++i] : null;
                }
                else Positional.Add(s);
            }
        }

        public List<string> Positional { get; } = new();
        public bool Flag(string name) => _opts.ContainsKey(name);
        public string? Option(string name) => _opts.TryGetValue(name, out var v) ? v : null;
    }
}
