using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HddLib.Core.Scanning;
using HddLib.Core.Settings;
using HddLib.Core.Volumes;
using HddLib.Data;

namespace HddLib.App;

/// <summary>絞り込みの選択肢（表示名と値）。</summary>
public sealed record FilterOption<T>(string Label, T Value)
{
    public override string ToString() => Label;
}

public partial class MainViewModel : ObservableObject
{
    private const int ListLimit = 5000;

    private readonly CatalogDb _db;
    private readonly SettingsStore _settings;
    private readonly SearchRepository _search;
    private readonly VolumeRepository _volumes;
    private readonly DispatcherTimer _searchTimer;
    private readonly DispatcherTimer _mountTimer;
    private CancellationTokenSource? _scanCts;
    private bool _refreshingMounts;
    private IReadOnlyList<VolumeProbe> _unregistered = Array.Empty<VolumeProbe>();
    private bool _suppressList;

    public MainViewModel(CatalogDb db, SettingsStore settings)
    {
        _db = db;
        _settings = settings;
        _search = new SearchRepository(db);
        _volumes = new VolumeRepository(db);

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); RefreshList(); };
        _mountTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _mountTimer.Tick += async (_, _) => { _mountTimer.Stop(); await RefreshMountsAsync(); };

        categories = BuildCategories(settings.LoadExtensions());
        selectedCategory = categories[0];
        selectedPeriod = Periods[0];
        selectedSize = Sizes[0];

        ReloadTree();
        _ = RefreshMountsAsync();
    }

    private static IReadOnlyList<FilterOption<IReadOnlyList<string>?>> BuildCategories(ExtensionSettings exts)
        => new[] { new FilterOption<IReadOnlyList<string>?>("すべての種類", null) }
            .Concat(exts.Categories.Where(c => c.Enabled).Select(c => new FilterOption<IReadOnlyList<string>?>(c.Name, c.Extensions.Select(ExtensionFilter.Normalize).ToList())))
            .ToList();

    /// <summary>管理対象の拡張子と、全体の除外プリセットを編集する。</summary>
    [RelayCommand]
    private void ShowSettings()
    {
        var w = new SettingsWindow(_settings, _db) { Owner = Application.Current.MainWindow };
        if (w.ShowDialog() != true) return;
        Categories = BuildCategories(_settings.LoadExtensions());
        SelectedCategory = Categories[0];
        ScanProgressText = "設定を保存しました。追加した拡張子・変えた除外ルールは、次のスキャンから反映されます";
    }

    // ---- 表示するもの ----

    public ObservableCollection<TreeNode> Tree { get; } = new();
    public ObservableCollection<FileHit> Items { get; } = new();
    public ObservableCollection<FileHit> Copies { get; } = new();

    [ObservableProperty] private TreeNode? selectedNode;
    [ObservableProperty] private FileHit? selectedItem;
    [ObservableProperty] private string searchText = "";
    [ObservableProperty] private string listTitle = "";
    [ObservableProperty] private string statusText = "";
    [ObservableProperty] private string copiesText = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ScanSelectedCommand), nameof(AddAndScanCommand))] private bool isScanning;
    [ObservableProperty] private string scanProgressText = "";
    [ObservableProperty] private int errorCount;

    // ---- 絞り込み ----

    [ObservableProperty] private IReadOnlyList<FilterOption<IReadOnlyList<string>?>> categories;

    public IReadOnlyList<FilterOption<(int? MinDays, int? MaxDays)>> Periods { get; } = new[]
    {
        new FilterOption<(int?, int?)>("すべての期間", (null, null)),
        new FilterOption<(int?, int?)>("1か月以内に更新", (null, 31)),
        new FilterOption<(int?, int?)>("1年以内に更新", (null, 366)),
        new FilterOption<(int?, int?)>("1年以上前に更新", (366, null)),
        new FilterOption<(int?, int?)>("5年以上前に更新", (365 * 5 + 1, null)),
    };

    public IReadOnlyList<FilterOption<long?>> Sizes { get; } = new[]
    {
        new FilterOption<long?>("すべてのサイズ", null),
        new FilterOption<long?>("1 MB 以上", 1L << 20),
        new FilterOption<long?>("100 MB 以上", 100L << 20),
        new FilterOption<long?>("1 GB 以上", 1L << 30),
        new FilterOption<long?>("10 GB 以上", 10L << 30),
    };

    [ObservableProperty] private FilterOption<IReadOnlyList<string>?> selectedCategory;
    [ObservableProperty] private FilterOption<(int? MinDays, int? MaxDays)> selectedPeriod;
    [ObservableProperty] private FilterOption<long?> selectedSize;
    /// <summary>検索をツリーで選んだ場所の中だけにする。</summary>
    [ObservableProperty] private bool searchInSelection;
    /// <summary>フォルダ表示で配下のすべてのファイルを出す。</summary>
    [ObservableProperty] private bool includeSubfolders;
    /// <summary>ツリーをサイズの大きい順に並べる。</summary>
    [ObservableProperty] private bool sortTreeBySize;

    partial void OnSelectedCategoryChanged(FilterOption<IReadOnlyList<string>?> value) => RefreshList();
    partial void OnSelectedPeriodChanged(FilterOption<(int? MinDays, int? MaxDays)> value) => RefreshList();
    partial void OnSelectedSizeChanged(FilterOption<long?> value) => RefreshList();
    partial void OnSearchInSelectionChanged(bool value) => RefreshList();
    partial void OnIncludeSubfoldersChanged(bool value) => RefreshList();

    partial void OnSortTreeBySizeChanged(bool value)
    {
        TreeOptions.SortBySize = value;
        var sel = SelectedNode;
        ReloadTree();
        if (sel != null) Reveal(sel);
    }

    public string DataDir => _settings.DataDir;

    partial void OnSelectedNodeChanged(TreeNode? value)
    {
        ScanSelectedCommand.NotifyCanExecuteChanged();
        OpenInExplorerCommand.NotifyCanExecuteChanged();
        EditVolumeCommand.NotifyCanExecuteChanged();
        ExcludeFolderCommand.NotifyCanExecuteChanged();
        if (!_suppressList && (SearchText.Trim().Length == 0 || SearchInSelection)) RefreshList();
    }

    partial void OnSearchTextChanged(string value)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    partial void OnSelectedItemChanged(FileHit? value)
    {
        Copies.Clear();
        CopiesText = "";
        if (value == null) return;
        foreach (var c in _search.SameNameAndSize(value.FileId)) Copies.Add(c);
        CopiesText = Copies.Count == 0 ? "同じ名前・サイズのファイルは他にありません" : $"同じ名前・サイズのファイルが他に {Copies.Count} 件あります（重複の候補）";
    }

    /// <summary>選んだノードのボリュームとフォルダ。</summary>
    private (long VolumeId, string Rel, DirNode? Dir)? SelectedScope => SelectedNode switch
    {
        FolderNode f => (f.VolumeNode.Volume.Id, f.Dir.RelPath, f.Dir),
        VolumeNode v => (v.Volume.Id, "", v.RootDir),
        _ => null,
    };

    private bool HasFilters => SelectedCategory.Value != null || SelectedPeriod.Value != (null, null) || SelectedSize.Value != null;

    /// <summary>一覧を作り直す。検索語があれば検索、無ければツリーで選んだフォルダの中身（絞り込み付き）。</summary>
    private void RefreshList()
    {
        var text = SearchText.Trim();
        var scope = SelectedScope;
        Items.Clear();

        // 検索語も絞り込みも無く、配下も含めないなら、フォルダ直下をそのまま出す
        if (text.Length == 0 && !HasFilters && !IncludeSubfolders)
        {
            if (scope?.Dir is not { } dir)
            {
                ListTitle = SelectedNode is NewDriveNode ? "未登録のドライブです。右クリック →「登録してスキャン」" : "ツリーでドライブかフォルダを選ぶか、名前で検索してください";
                return;
            }
            foreach (var f in _search.FilesIn(dir.Id)) Items.Add(f);
            ListTitle = $"{SelectedNode!.Name}  — 直下のファイル {Items.Count:N0} 件（配下すべて {dir.FileCount:N0} 件 {VolumeRepository.FormatSize(dir.TotalSize)}）";
            return;
        }

        bool useScope = text.Length == 0 || SearchInSelection;
        if (text.Length == 0 && scope == null)
        {
            ListTitle = "ツリーでドライブかフォルダを選んでください";
            return;
        }

        var (minDays, maxDays) = SelectedPeriod.Value;
        var now = DateTime.UtcNow;
        var q = new FileQuery
        {
            Text = text,
            VolumeId = useScope ? scope?.VolumeId : null,
            UnderRelPath = useScope ? scope?.Rel : null,
            Extensions = SelectedCategory.Value,
            MinSize = SelectedSize.Value,
            ModifiedBeforeUtc = minDays is int a ? now.AddDays(-a) : null,
            ModifiedAfterUtc = maxDays is int b ? now.AddDays(-b) : null,
            OrderBySizeDesc = text.Length == 0 && SelectedSize.Value != null,
            Limit = ListLimit,
        };
        var hits = _search.Find(q);
        foreach (var h in hits) Items.Add(h);

        var where = useScope && scope != null ? $"{SelectedNode!.Name} の中" : "すべてのボリューム";
        var what = text.Length > 0 ? $"「{text}」の検索結果" : "配下のファイル";
        var filters = string.Join("・", new[] { SelectedCategory, (object)SelectedPeriod, SelectedSize }
            .Select(o => o.ToString()!).Where(s => !s.StartsWith("すべて", StringComparison.Ordinal)));
        ListTitle = $"{where}  {what}{(filters.Length > 0 ? "（" + filters + "）" : "")}  {hits.Count:N0} 件{(hits.Count >= ListLimit ? "（上限）" : "")}";
    }

    // ---- ツリー ----

    /// <summary>ツリーを DB から作り直す。PC・NAS ごと、外付けHDD・未登録のドライブはそれぞれ1つのまとまりにする。</summary>
    [RelayCommand]
    public void ReloadTree()
    {
        _suppressList = true;
        try
        {
            Tree.Clear();
            var vols = _volumes.All().Select(v => new VolumeNode(v, _search)).ToList();

            foreach (var g in vols.Where(v => v.Volume.Kind != MediaKind.External && v.Volume.HostName != null)
                                 .GroupBy(v => v.Volume.HostName!, StringComparer.OrdinalIgnoreCase)
                                 .OrderBy(g => g.Key.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                                 .ThenBy(g => g.Key))
            {
                bool isNet = g.All(v => v.Volume.Kind == MediaKind.Network);
                Tree.Add(new GroupNode(g.Key, isNet ? "🌐" : "🖥", g));
            }
            var ext = vols.Where(v => v.Volume.Kind == MediaKind.External || v.Volume.HostName == null).ToList();
            if (ext.Count > 0) Tree.Add(new GroupNode("外付けHDD", "🔌", ext));
            if (_unregistered.Count > 0)
                Tree.Add(new GroupNode("未登録のドライブ", "➕", _unregistered.Select(p => new NewDriveNode(p)), $"{_unregistered.Count} 台"));

            ErrorCount = _search.ScanErrors().Count;
            var stale = vols.Count(v => v.IsStale);
            StatusText = $"ボリューム {vols.Count} 台（接続中 {vols.Count(v => v.IsOnlineNow)}）  " +
                         $"管理対象 {vols.Sum(v => v.FileCount):N0} 件 {VolumeRepository.FormatSize(vols.Sum(v => v.TotalSize))}" +
                         (stale > 0 ? $"  {TreeOptions.StaleDays} 日以上調査していない {stale} 台" : "");
        }
        finally
        {
            _suppressList = false;
        }
        SelectedNode = null;
        RefreshList();
    }

    /// <summary>ドライブの抜き差しを知らせてもらう（MainWindow の WM_DEVICECHANGE から）。少し待ってからまとめて調べる。</summary>
    public void OnDevicesChanged()
    {
        _mountTimer.Stop();
        _mountTimer.Start();
    }

    /// <summary>つながっているドライブを調べ直し（ドライブレターの変化に追従・未登録のドライブを見つける）、ツリーを作り直す。</summary>
    [RelayCommand]
    private async Task RefreshMountsAsync()
    {
        if (_refreshingMounts) return;
        _refreshingMounts = true;
        try
        {
            var dbPath = _db.Path;
            // ネットワークドライブの応答待ちで画面が止まらないよう、別スレッド・別の接続で調べる
            var result = await Task.Run(() =>
            {
                using var db = CatalogDb.Open(dbPath);
                return new VolumeRepository(db).RefreshMounts();
            });
            _unregistered = result.Unregistered;
            if (!IsScanning)
            {
                var sel = SelectedNode;
                ReloadTree();
                if (sel != null) Reveal(sel);
                if (result.Changed > 0) ScanProgressText = $"ドライブの場所が変わったボリュームを {result.Changed} 台見つけました";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ScanProgressText = "ドライブの確認に失敗しました: " + ex.Message;
        }
        finally
        {
            _refreshingMounts = false;
        }
    }

    /// <summary>作り直したツリーで、前に選んでいたもの（同じボリューム・フォルダ）を選び直す。</summary>
    private void Reveal(TreeNode old)
    {
        switch (old)
        {
            case FolderNode f: RevealFolder(f.VolumeNode.Volume.Id, f.Dir.RelPath); break;
            case VolumeNode v: RevealFolder(v.Volume.Id, ""); break;
        }
    }

    /// <summary>ツリーを開いていき、ボリュームのフォルダを選ぶ。見つかった一番深いところを選ぶ。</summary>
    public TreeNode? RevealFolder(long volumeId, string rel)
    {
        var vol = Tree.SelectMany(g => g.Children).OfType<VolumeNode>().FirstOrDefault(v => v.Volume.Id == volumeId);
        if (vol == null) return null;
        TreeNode node = vol;
        if (rel.Length > 0)
        {
            var parts = rel.Split('\\');
            for (int i = 0; i < parts.Length; i++)
            {
                var target = string.Join('\\', parts.Take(i + 1));
                node.EnsureLoaded();
                var next = node.Children.OfType<FolderNode>().FirstOrDefault(c => c.Dir.RelPath.Equals(target, StringComparison.OrdinalIgnoreCase));
                if (next == null) break;
                node.IsExpanded = true;
                node = next;
            }
        }
        node.IsSelected = true;
        SelectedNode = node;   // 画面にまだ項目ができていないときも選んだことにする
        return node;
    }

    /// <summary>一覧のファイルがあるフォルダをツリーで開き、一覧でそのファイルを選ぶ。</summary>
    [RelayCommand]
    private void JumpToItem(FileHit? hit)
    {
        hit ??= SelectedItem;
        if (hit == null) return;
        _suppressList = true;
        SearchText = "";
        _searchTimer.Stop();
        IncludeSubfolders = false;
        _suppressList = false;
        RevealFolder(hit.VolumeId, hit.DirRel);
        RefreshList();
        SelectedItem = Items.FirstOrDefault(i => i.FileId == hit.FileId);
        JumpedToItem?.Invoke(SelectedItem);
    }

    /// <summary>一覧の行を見えるところまで動かすため、画面に知らせる。</summary>
    public event Action<FileHit?>? JumpedToItem;

    // ---- スキャン ----

    private bool CanScanSelected() => !IsScanning && SelectedNode is VolumeNode { IsOnlineNow: true } or FolderNode { IsOnline: true } or NewDriveNode;

    /// <summary>選んだボリューム（スキャン対象フォルダすべて）またはフォルダ（その中だけ）をスキャンする。未登録のドライブは登録する。</summary>
    [RelayCommand(CanExecute = nameof(CanScanSelected))]
    private Task ScanSelected()
    {
        var path = SelectedNode switch
        {
            VolumeNode v => v.Volume.LastMount,
            FolderNode f => f.FullPath,
            NewDriveNode n => n.Probe.RootPath,
            _ => null,
        };
        return path == null ? Task.CompletedTask : ScanPath(path);
    }

    private bool CanAdd() => !IsScanning;

    /// <summary>フォルダを選んで、そのボリュームを登録・スキャンする。</summary>
    [RelayCommand(CanExecute = nameof(CanAdd))]
    private Task AddAndScan()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "スキャンするドライブ・共有フォルダを選んでください（ドライブのルートを選ぶとドライブ全体）",
        };
        return dlg.ShowDialog() == true ? ScanPath(dlg.FolderName) : Task.CompletedTask;
    }

    [RelayCommand]
    private void CancelScan() => _scanCts?.Cancel();

    /// <summary>
    /// スキャンした場所（スキャン対象フォルダごと）のファイルのうち、同じサイズのものが他にもあって未計算のものの部分ハッシュを計算する。
    /// 他の場所のファイルは読まない。計算するものが無ければ null。
    /// </summary>
    private async Task<string?> QuickHashAfterScan(VolumeScanResult result, string head, CancellationToken ct)
    {
        var dbPath = _db.Path;
        var online = _volumes.OnlineMounts();
        var scopes = result.Roots.Where(r => r.Applied != null)
            .Select(r => new DupScope(result.Volume.Id, r.RelPath, ""))
            .ToList();
        if (scopes.Count == 0) return null;
        var title = $"{head}部分ハッシュ";
        var progress = new Progress<HashProgress>(p =>
            ScanProgressText = $"{title}: {p.Done:N0}/{p.Total:N0}  {VolumeRepository.FormatSize(p.Bytes)}/{VolumeRepository.FormatSize(p.TotalBytes)}  {p.Elapsed:mm\\:ss}  {p.Current}");
        var r = await Task.Run(() =>
        {
            using var db = CatalogDb.Open(dbPath);
            var repo = new DuplicateRepository(db);
            // スキャンした場所のファイルだけ。他の場所の相手は、その場所のスキャンか重複画面で計算する
            var targets = scopes.SelectMany(s => repo.PendingQuickHashInside(online, s))
                .DistinctBy(t => t.FileId).ToList();
            return targets.Count == 0 ? null : new HashRunner(repo).RunQuick(targets, progress, ct);
        });
        if (r == null) return null;
        return $"部分ハッシュ {r.Hashed:N0} 件 {r.Elapsed.TotalSeconds:0.0} 秒" +
               (r.Errors > 0 ? $"（読めなかったもの {r.Errors}）" : "") +
               (r.Cancelled ? "（キャンセル。計算済みの分は保存）" : "");
    }

    private Task ScanPath(string path) => ScanPaths(new[] { path });

    /// <summary>順にスキャンする（一括スキャン）。1つ失敗しても次へ進む。</summary>
    private async Task ScanPaths(IReadOnlyList<string> paths)
    {
        IsScanning = true;
        _scanCts = new CancellationTokenSource();
        var sel = SelectedNode;
        var summaries = new List<string>();
        VolumeScanResult? last = null;
        var newVolumes = new List<long>();
        try
        {
            for (int i = 0; i < paths.Count; i++)
            {
                var path = paths[i];
                var head = paths.Count > 1 ? $"[{i + 1}/{paths.Count}] " : "";
                var progress = new Progress<(string Root, ScanProgress P)>(x =>
                    ScanProgressText = $"{head}スキャン中: {x.P.Files:N0} 件 {VolumeRepository.FormatSize(x.P.Bytes)}  フォルダ {x.P.Directories:N0}  {x.P.Elapsed:mm\\:ss}  {x.P.CurrentDir}");
                try
                {
                    var dbPath = _db.Path;
                    var ct = _scanCts.Token;
                    // スキャンは別スレッド・別の接続で行う（WAL なので画面側の読み出しと同時に使える）
                    var result = await Task.Run(() =>
                    {
                        using var db = CatalogDb.Open(dbPath);
                        return new CatalogScanner(db, _settings).Scan(path, writeIdFile: true, progress: progress, ct: ct);
                    });
                    last = result;
                    if (result.IsNewVolume) newVolumes.Add(result.Volume.Id);
                    var lines = result.Roots.Select(r =>
                        r.Applied is { } a
                            ? $"{(r.RelPath.Length == 0 ? "(全体)" : r.RelPath)}: {r.Summary.Files:N0} 件  追加 {a.Added:N0} / 変更 {a.Changed:N0} / 削除 {a.Removed:N0} / 飛ばしたフォルダ {a.Errors:N0}  {r.Summary.Elapsed.TotalSeconds:0.0} 秒"
                            : $"{r.RelPath}: {r.Error}");
                    summaries.Add($"{result.Volume.DisplayName}  " + string.Join("   ", lines));
                    if (result.Warning != null) DarkMessageBox.Show(result.Warning, "HddLib", MessageBoxButton.OK, MessageBoxImage.Warning);
                    _unregistered = _unregistered.Where(u => !u.RootPath.Equals(result.Volume.LastMount, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (result.Cancelled) { summaries.Add("キャンセルしました（そのボリュームの DB は変えていません）"); break; }

                    // 続けて、スキャンした場所の重複候補の部分ハッシュを計算する（設定で切り替え）
                    if (_settings.LoadApp().QuickHashAfterScan)
                    {
                        var h = await QuickHashAfterScan(result, head, ct: _scanCts.Token);
                        if (h != null) summaries.Add(h);
                        if (_scanCts.IsCancellationRequested) break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    summaries.Add($"{path}: スキャンできませんでした: {ex.Message}");
                }
            }
            ScanProgressText = (paths.Count > 1 ? $"一括スキャン完了（{paths.Count} か所）  " : "スキャン完了  ") + string.Join("  ／  ", summaries);

            ReloadTree();
            _dupWindow?.Reload();
            if (paths.Count == 1 && sel is FolderNode f) RevealFolder(f.VolumeNode.Volume.Id, f.Dir.RelPath);
            else if (last != null) RevealFolder(last.Volume.Id, "");
            if (paths.Count == 1 && newVolumes.Count == 1 && SelectedNode is VolumeNode)
                EditVolume();   // 新しく登録したら表示名・保管場所を決めてもらう
        }
        finally
        {
            IsScanning = false;
            _scanCts.Dispose();
            _scanCts = null;
        }
    }

    /// <summary>つながっている登録済みのボリュームをすべてスキャンする。</summary>
    [RelayCommand(CanExecute = nameof(CanAdd))]
    private Task ScanAllOnline()
    {
        var targets = _volumes.All().Where(VolumeRepository.IsOnline).ToList();
        if (targets.Count == 0) return Task.CompletedTask;
        var names = string.Join("\n", targets.Select(v => $"・{v.DisplayName}（{v.LastMount}）"));
        if (DarkMessageBox.Show($"つながっている {targets.Count} 台のボリュームを順にスキャンします。\n\n{names}", "一括スキャン",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return Task.CompletedTask;
        return ScanPaths(targets.Select(v => v.LastMount!).ToList());
    }

    /// <summary>ネットワークの PC・NAS の共有を調べて、登録・スキャンする。</summary>
    [RelayCommand(CanExecute = nameof(CanAdd))]
    private Task AddHost()
    {
        var w = new HostWindow(_volumes) { Owner = Application.Current.MainWindow };
        return w.ShowDialog() == true ? ScanPaths(w.SelectedPaths) : Task.CompletedTask;
    }

    // ---- 他PCとの受け渡し・CSV ----

    /// <summary>他の PC で hddscan export したカタログを取り込む。</summary>
    [RelayCommand(CanExecute = nameof(CanAdd))]
    private void Import()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "取り込むカタログ（他の PC で hddscan export したもの）",
            Filter = "HddLib カタログ (*.hddlib)|*.hddlib|すべてのファイル (*.*)|*.*",
        };
        if (dlg.ShowDialog() == true) ImportFile(dlg.FileName);
    }

    /// <summary>カタログを取り込む（ドラッグ＆ドロップからも呼ぶ）。取り込む前に何が起きるかを見せて確かめる。</summary>
    public void ImportFile(string path)
    {
        try
        {
            var ex = new CatalogExchange(_db);
            var plan = ex.Plan(path);
            if (plan.Count == 0)
            {
                DarkMessageBox.Show("このカタログにはボリュームがありません。", "取り込み");
                return;
            }
            var text = string.Join("\n", plan.Select(p =>
                $"・[{p.HostName ?? "外付け"}] {p.DisplayName}  {p.FileCount:N0} 件  調査日 {UtcTextToLocalConverter.Format(p.SourceScannedAt)}\n　→ {p.ActionText}"));
            bool any = plan.Any(p => p.Action is ImportAction.Add or ImportAction.Replace);
            bool hasOlder = plan.Any(p => p.Action == ImportAction.SkipOlder);
            var buttons = hasOlder ? MessageBoxButton.YesNoCancel : MessageBoxButton.OKCancel;
            var msg = $"{Path.GetFileName(path)} を取り込みます。\n\n{text}" +
                      (hasOlder ? "\n\n［はい］新しいものだけ取り込む　［いいえ］古いものも含めてすべて置き換える" : "");
            var answer = DarkMessageBox.Show(msg, "取り込み", buttons, MessageBoxImage.Question);
            if (answer is MessageBoxResult.Cancel or MessageBoxResult.None) return;
            bool force = answer == MessageBoxResult.No;
            if (!any && !force) return;
            var r = ex.Import(path, force);
            ReloadTree();
            _dupWindow?.Reload();
            ScanProgressText = $"取り込みました: 追加 {r.Added} / 置き換え {r.Replaced} / 取り込まない {r.Skipped}  ファイル {r.Files:N0} 件";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        {
            DarkMessageBox.Show("取り込めませんでした。\n" + ex.Message, "取り込み", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>このカタログを書き出す（別の PC の HddLib で取り込める）。</summary>
    [RelayCommand]
    private void Export()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "カタログの書き出し先",
            FileName = CatalogExchange.DefaultExportName(),
            Filter = "HddLib カタログ (*.hddlib)|*.hddlib",
        };
        if (dlg.ShowDialog() != true) return;
        new CatalogExchange(_db).Export(dlg.FileName);
        ScanProgressText = $"カタログを書き出しました: {dlg.FileName}";
    }

    /// <summary>右側の一覧を CSV（Excel で開ける UTF-8 BOM 付き）に保存する。</summary>
    [RelayCommand]
    private void ExportCsv()
    {
        if (Items.Count == 0) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "一覧を CSV に保存",
            FileName = $"HddLib_{DateTime.Now:yyyyMMdd_HHmm}.csv",
            Filter = "CSV (*.csv)|*.csv",
        };
        if (dlg.ShowDialog() != true) return;
        static string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("ボリューム,保管場所,フォルダ,名前,種類,サイズ(バイト),更新日時,初回確認日,最終確認日,フルパス");
        foreach (var h in Items)
            sb.AppendLine(string.Join(",", Q(h.VolumeName), Q(h.LocationNote), Q(h.DirRel), Q(h.Name), Q(h.Ext), h.Size,
                Q(h.MtimeUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss")), Q(UtcTextToLocalConverter.Format(h.FirstSeenAt)),
                Q(UtcTextToLocalConverter.Format(h.LastSeenAt)), Q(h.FullPath)));
        File.WriteAllText(dlg.FileName, sb.ToString(), new System.Text.UTF8Encoding(true));
        ScanProgressText = $"{Items.Count:N0} 件を CSV に保存しました: {dlg.FileName}";
    }

    [RelayCommand]
    private void ShowStats()
    {
        var w = new StatsWindow(_db, _settings.LoadExtensions()) { Owner = Application.Current.MainWindow };
        w.Show();
    }

    // ---- ボリュームの設定・除外 ----

    private VolumeNode? SelectedVolumeNode => SelectedNode switch
    {
        VolumeNode v => v,
        FolderNode f => f.VolumeNode,
        _ => null,
    };

    private bool CanEditVolume() => SelectedVolumeNode != null && !IsScanning;

    [RelayCommand(CanExecute = nameof(CanEditVolume))]
    private void EditVolume()
    {
        if (SelectedVolumeNode is not { } vn) return;
        var vol = _volumes.Get(vn.Volume.Id);
        if (vol == null) return;
        var w = new VolumeSettingsWindow(_volumes, vol, _settings.LoadExclude(), vn.IsOnlineNow) { Owner = Application.Current.MainWindow };
        if (w.ShowDialog() == true)
        {
            ReloadTree();
            RevealFolder(vol.Id, "");
        }
    }

    private bool CanExcludeFolder() => SelectedNode is FolderNode && !IsScanning;

    [RelayCommand(CanExecute = nameof(CanExcludeFolder))]
    private void ExcludeFolder()
    {
        if (SelectedNode is not FolderNode f) return;
        var ok = DarkMessageBox.Show(
            $"「{f.VolumeNode.Name}」の \\{f.Dir.RelPath} を除外します。\n\n" +
            $"・このボリュームの除外ルールに加え、今後のスキャンで調べなくなります\n" +
            $"・カタログからこのフォルダの記録（{f.Dir.FileCount:N0} 件）を今すぐ消します（ファイル自体には触りません）",
            "このフォルダを除外", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (ok != MessageBoxResult.OK) return;
        var removed = _volumes.ExcludeFolder(f.VolumeNode.Volume.Id, f.Dir.RelPath);
        var vid = f.VolumeNode.Volume.Id;
        var parent = ScanWriter.ParentOf(f.Dir.RelPath) ?? "";
        ReloadTree();
        RevealFolder(vid, parent);
        ScanProgressText = $"\\{f.Dir.RelPath} を除外しました（記録 {removed:N0} 件を消しました）";
    }

    private DuplicatesWindow? _dupWindow;

    /// <summary>重複とバックアップの画面を開く（開いていれば前に出す）。メイン画面と並べて使える。</summary>
    [RelayCommand]
    private void ShowDuplicates() => OpenDuplicates();

    /// <summary>ツリーで選んでいるボリューム・フォルダに関係する重複を調べる。</summary>
    [RelayCommand]
    private void ShowDuplicatesForSelected()
    {
        OpenDuplicates();
        _dupWindow?.SetScope(SelectedDupScope());
        _dupWindow?.ShowFolderView();
    }

    /// <summary>ツリーで選んでいる場所を、重複を調べる範囲として表したもの。</summary>
    private DupScope? SelectedDupScope() => SelectedNode switch
    {
        FolderNode f => new DupScope(f.VolumeNode.Volume.Id, f.Dir.RelPath, $"{f.VolumeNode.Name}  \\{f.Dir.RelPath}"),
        VolumeNode v => new DupScope(v.Volume.Id, "", $"{v.Name}（ボリューム全体）"),
        _ => null,
    };

    private void OpenDuplicates()
    {
        if (_dupWindow is { IsLoaded: true })
        {
            _dupWindow.Activate();
            return;
        }
        _dupWindow = new DuplicatesWindow(_db,
            hit => { JumpToItem(hit); Application.Current.MainWindow.Activate(); },
            (vid, rel) =>
            {
                _suppressList = true;
                SearchText = "";
                _suppressList = false;
                RevealFolder(vid, rel);
                Application.Current.MainWindow.Activate();
            },
            SelectedDupScope)
        { Owner = Application.Current.MainWindow };
        _dupWindow.Closed += (_, _) => _dupWindow = null;
        _dupWindow.Show();
    }

    [RelayCommand]
    private void ShowImageBackups()
    {
        var w = new ImageBackupsWindow(new ImageBackupRepository(_db).All(), (vid, rel) =>
        {
            _suppressList = true;
            SearchText = "";
            _suppressList = false;
            RevealFolder(vid, rel);
            Application.Current.MainWindow.Activate();
        })
        { Owner = Application.Current.MainWindow };
        w.Show();
    }

    [RelayCommand]
    private void ShowErrors()
    {
        var w = new ErrorsWindow(_search.ScanErrors()) { Owner = Application.Current.MainWindow };
        w.ShowDialog();
    }

    // ---- エクスプローラー・コピー・バックアップ ----

    private bool CanOpenInExplorer() => SelectedNode is VolumeNode { IsOnlineNow: true } or FolderNode { IsOnline: true } or NewDriveNode;

    [RelayCommand(CanExecute = nameof(CanOpenInExplorer))]
    private void OpenInExplorer()
    {
        var path = SelectedNode switch
        {
            VolumeNode v => v.Volume.LastMount,
            FolderNode f => f.FullPath,
            NewDriveNode n => n.Probe.RootPath,
            _ => null,
        };
        if (path != null && Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
    }

    /// <summary>ファイルをエクスプローラーで選択した状態で開く。</summary>
    [RelayCommand]
    private void RevealItem(FileHit? f)
    {
        f ??= SelectedItem;
        if (f == null) return;
        if (File.Exists(f.FullPath)) Process.Start("explorer.exe", $"/select,\"{f.FullPath}\"");
        else DarkMessageBox.Show($"今は見つかりません（ドライブが未接続か、移動・削除された可能性があります）。\n{f.FullPath}", "HddLib");
    }

    /// <summary>ファイルを関連付けられたアプリで開く（ドライブがつながっているときだけ）。</summary>
    [RelayCommand]
    private void OpenItem(FileHit? f)
    {
        f ??= SelectedItem;
        if (f == null) return;
        if (!File.Exists(f.FullPath))
        {
            DarkMessageBox.Show($"今は開けません（ドライブが未接続か、移動・削除された可能性があります）。\n{f.FullPath}", "HddLib");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(f.FullPath) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // 関連付けが無い拡張子など
            DarkMessageBox.Show($"開けませんでした: {ex.Message}\n{f.FullPath}", "HddLib");
        }
    }

    [RelayCommand]
    private void CopyPath(FileHit? f)
    {
        f ??= SelectedItem;
        if (f != null) Clipboard.SetText(f.FullPath);
    }

    [RelayCommand]
    private void Backup()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "DB のバックアップ先",
            FileName = $"catalog_{DateTime.Now:yyyyMMdd_HHmm}.db",
            Filter = "SQLite DB (*.db)|*.db",
        };
        if (dlg.ShowDialog() != true) return;
        _db.BackupTo(dlg.FileName);
        ScanProgressText = $"DB をバックアップしました: {dlg.FileName}";
    }

    [RelayCommand]
    private void OpenDataFolder() => Process.Start("explorer.exe", $"\"{_settings.DataDir}\"");
}
