using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HddLib.Data;

namespace HddLib.App;

/// <summary>ファイルの重複・フォルダの重複・バックアップの無いファイルを調べる画面。</summary>
public partial class DuplicatesWindow : Window
{
    private readonly CatalogDb _db;
    private readonly DuplicateRepository _repo;
    private readonly VolumeRepository _volumes;
    private readonly Action<FileHit> _jumpToFile;
    private readonly Action<long, string> _jumpToFolder;
    private readonly Func<DupScope?> _currentScope;
    private readonly DispatcherTimer _filterTimer;
    private CancellationTokenSource? _cts;
    private bool _filesLoaded, _folderViewLoaded, _foldersLoaded, _uniqueLoaded;
    private CopyTreeNode? _selectedNode;
    private DupScope? _scope;
    private DupFilter _filter = DupFilter.None;
    private bool _suppressFilter;
    private bool _rendered;

    /// <param name="currentScope">メイン画面のツリーで選んでいる場所（範囲にするとき使う）</param>
    public DuplicatesWindow(CatalogDb db, Action<FileHit> jumpToFile, Action<long, string> jumpToFolder, Func<DupScope?> currentScope)
    {
        InitializeComponent();
        _db = db;
        _repo = new DuplicateRepository(db);
        _volumes = new VolumeRepository(db);
        _jumpToFile = jumpToFile;
        _jumpToFolder = jumpToFolder;
        _currentScope = currentScope;
        // 文字を打っている間は読み直さず、止まってから絞り込む
        _filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _filterTimer.Tick += (_, _) => { _filterTimer.Stop(); ApplyFilter(); };
        FilterBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) FilterBox.Text = "";
            else if (e.Key == Key.Enter) { _filterTimer.Stop(); ApplyFilter(); }
        };
        // WPF が最初に描くまでの下地も暗くする
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is System.Windows.Interop.HwndSource src)
                src.CompositionTarget.BackgroundColor = System.Windows.Media.Color.FromRgb(0x1E, 0x1E, 0x1E);
        };
        // 読み込みは重いので、暗い画面を一度描いてから始める（Loaded で読むと描画まで真っ白のまま待たされる）
        ContentRendered += (_, _) =>
        {
            ProgressText.Text = "読み込み中…";
            Dispatcher.BeginInvoke(() =>
            {
                _rendered = true;
                ApplyFilter();
                if (ProgressText.Text == "読み込み中…") ProgressText.Text = "";
            }, DispatcherPriority.Background);
        };
        Closing += (_, _) => _cts?.Cancel();
    }

    /// <summary>スキャンや除外のあとに、表示している内容を読み直す。</summary>
    public void Reload()
    {
        _filesLoaded = _folderViewLoaded = _foldersLoaded = _uniqueLoaded = false;
        LoadCurrentTab();
    }

    /// <summary>範囲を決めて読み直す（null ならすべて）。</summary>
    public void SetScope(DupScope? scope)
    {
        _scope = scope;
        ScopeText.Text = scope?.Label ?? "すべてのボリューム";
        InsideOnlyBox.IsEnabled = scope != null;
        if (_rendered) ApplyFilter();
    }

    // ---- 範囲と絞り込み ----

    private void ApplyFilter()
    {
        _filter = new DupFilter
        {
            Text = FilterBox.Text.Trim(),
            MinSize = MinSizeBox.SelectedItem is ComboBoxItem { Tag: string t } && long.TryParse(t, out var min) ? min : 0,
            Spread = Math.Max(0, GroupFilter.SelectedIndex),
            Status = Math.Max(0, StatusFilter.SelectedIndex),
            Scope = _scope,
            InsideOnly = _scope != null && InsideOnlyBox.IsChecked == true,
        };
        Reload();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (_rendered && !_suppressFilter) ApplyFilter();
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private void ClearFilter_Click(object sender, RoutedEventArgs e)
    {
        _suppressFilter = true;
        FilterBox.Text = "";
        MinSizeBox.SelectedIndex = GroupFilter.SelectedIndex = StatusFilter.SelectedIndex = 0;
        _suppressFilter = false;
        _filterTimer.Stop();
        ApplyFilter();
    }

    private void ScopeFromMain_Click(object sender, RoutedEventArgs e)
    {
        if (_currentScope() is { } s) SetScope(s);
        else ProgressText.Text = "メイン画面のツリーでボリュームかフォルダを選んでください";
    }

    private void ScopeAll_Click(object sender, RoutedEventArgs e) => SetScope(null);

    private void LoadCurrentTab()
    {
        Cursor = Cursors.Wait;
        try
        {
            switch (Tabs.SelectedIndex)
            {
                case 0 when !_filesLoaded: _filesLoaded = true; LoadFileGroups(); break;
                case 1 when !_folderViewLoaded: _folderViewLoaded = true; LoadFolderView(); break;
                case 2 when !_foldersLoaded: _foldersLoaded = true; LoadFolderGroups(); break;
                case 3 when !_uniqueLoaded: _uniqueLoaded = true; LoadUnique(); break;
            }
        }
        finally
        {
            Cursor = null;
        }
    }

    private bool HasNarrowing => _filter.Scope != null || !string.IsNullOrEmpty(_filter.Text) || _filter.MinSize > 0 || _filter.Spread != 0 || _filter.Status != 0;

    // ---- ファイルの重複 ----

    private void LoadFileGroups()
    {
        var res = _repo.FileGroups(_filter);
        GroupsGrid.ItemsSource = res.Groups;
        MembersGrid.ItemsSource = null;

        var online = _volumes.OnlineMounts();
        var sum = _repo.Summary(online);
        var pending = _repo.PendingQuickHashCount(online, _filter.Scope, _filter.InsideOnly, _filter.MinSize);
        FileSummary.Text = (HasNarrowing ? "絞り込み結果: " : "") +
                           $"重複のまとまり {res.TotalGroups:N0} 件  無駄な容量 {VolumeRepository.FormatSize(res.Wasted)}" +
                           $"（うち同じボリューム内 {VolumeRepository.FormatSize(res.SameVolumeWasted)}）" +
                           (HasNarrowing ? $"  ／ 全体では {sum.Groups:N0} 件 {VolumeRepository.FormatSize(sum.Wasted)}" : "") +
                           (res.TotalGroups > res.Groups.Count ? $"  （上位 {res.Groups.Count:N0} 件を表示）" : "");

        // 部分ハッシュが無いファイルは比べられないので、まだ計算していない件数を知らせる
        var scopeWord = _filter.Scope != null ? "範囲に関係する" : "";
        PendingText.Text =
            (pending.Online > 0 ? $"{scopeWord}部分ハッシュ未計算 {pending.Online:N0} 件 → 「部分ハッシュを計算」を押すと比べられます。" : "") +
            (pending.Offline > 0 ? $"  未接続のボリュームにある未計算 {pending.Offline:N0} 件（つないでから計算）" : "");
        PendingText.Visibility = PendingText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        EmptyHint.Text = res.TotalGroups > 0 ? "" :
            pending.Online + pending.Offline > 0
                ? $"見つかった重複はまだありません。\n{scopeWord}同じサイズのファイルが {pending.Online + pending.Offline:N0} 件ありますが、部分ハッシュ（中身の比較）が未計算です。\n" +
                  (pending.Online > 0 ? "上の「部分ハッシュを計算」を押してください。" : "それらのボリュームをつないでから計算してください。")
                : "条件に合う重複はありません。";
        EmptyHint.Visibility = EmptyHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void GroupsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => MembersGrid.ItemsSource = GroupsGrid.SelectedItem is DuplicateGroup g
            ? _repo.GroupMembers(g.Size, g.QuickHash, _filter.Scope, _filter.InsideOnly) : null;

    private async void Quick_Click(object sender, RoutedEventArgs e)
    {
        var targets = _repo.PendingQuickHash(_volumes.OnlineMounts(), 1, _filter.Scope, _filter.InsideOnly);
        if (targets.Count == 0)
        {
            ProgressText.Text = _filter.Scope != null
                ? $"「{_filter.Scope.Label}」に関係する、部分ハッシュを計算するファイルはありません（接続中のボリュームは計算済み）"
                : "部分ハッシュを計算するファイルはありません（接続中のボリュームはすべて計算済み）";
            return;
        }
        await RunHash(targets, full: false, $"部分ハッシュ {targets.Count:N0} ファイル");
    }

    private async void Full_Click(object sender, RoutedEventArgs e)
    {
        var groups = GroupsGrid.SelectedItems.OfType<DuplicateGroup>().ToList();
        if (groups.Count == 0)
        {
            ProgressText.Text = "確定させたいまとまりを上の一覧で選んでください（Ctrl・Shift で複数選べます）";
            return;
        }
        var online = _volumes.OnlineMounts();
        var targets = groups.SelectMany(g => _repo.PendingFullHash(online, g.Size, g.QuickHash)).ToList();
        if (targets.Count == 0)
        {
            ProgressText.Text = "選んだまとまりで、接続中のボリュームにある未確定のファイルはありません";
            return;
        }
        var bytes = targets.Sum(t => t.Size);
        // HDD は 100MB/s 程度として目安を出す
        var est = TimeSpan.FromSeconds(bytes / 100e6);
        if (est > TimeSpan.FromMinutes(1) &&
            DarkMessageBox.Show(this, $"{targets.Count:N0} ファイル {VolumeRepository.FormatSize(bytes)} を読みます。目安 {est:h\\:mm\\:ss}（途中でキャンセルできます）。始めますか？",
                "全体ハッシュ", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        await RunHash(targets, full: true, $"全体ハッシュ {targets.Count:N0} ファイル {VolumeRepository.FormatSize(bytes)}");
    }

    private async Task RunHash(IReadOnlyList<HashTarget> targets, bool full, string title)
    {
        QuickButton.IsEnabled = FullButton.IsEnabled = FolderQuickButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        _cts = new CancellationTokenSource();
        var progress = new Progress<HashProgress>(p =>
            ProgressText.Text = $"{title}: {p.Done:N0}/{p.Total:N0}  {VolumeRepository.FormatSize(p.Bytes)}/{VolumeRepository.FormatSize(p.TotalBytes)}  " +
                                $"エラー {p.Errors}  {p.Elapsed:mm\\:ss}  {p.Current}");
        try
        {
            var dbPath = _db.Path;
            var ct = _cts.Token;
            // 別スレッド・別の接続で計算する（画面は止めない）
            var r = await Task.Run(() =>
            {
                using var db = CatalogDb.Open(dbPath);
                var runner = new HashRunner(new DuplicateRepository(db));
                return full ? runner.RunFull(targets, progress, ct) : runner.RunQuick(targets, progress, ct);
            });
            ProgressText.Text = $"{title}: {(r.Cancelled ? "キャンセルしました（計算済みの分は保存）" : "完了")}  {r.Hashed:N0} 件  " +
                                $"読めなかったもの {r.Errors}  {r.Elapsed.TotalSeconds:0.0} 秒";
        }
        finally
        {
            QuickButton.IsEnabled = FullButton.IsEnabled = FolderQuickButton.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
            _cts.Dispose();
            _cts = null;
        }
        Reload();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void Members_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (MembersGrid.SelectedItem is FileHit h) _jumpToFile(h);
    }

    // ---- フォルダ別に見る ----

    /// <summary>「フォルダ別に見る」のタブを表に出す。</summary>
    public void ShowFolderView() => Tabs.SelectedIndex = 1;

    private void LoadFolderView()
    {
        var prevPath = _selectedNode?.RelPath;
        _selectedNode = null;
        ScopeTree.ItemsSource = null;
        DirFilesGrid.ItemsSource = null;
        CopiesGrid.ItemsSource = null;
        FolderViewSummary.Text = "";
        FolderViewHint.Visibility = Visibility.Visible;
        if (_filter.Scope is not { } scope)
        {
            FolderViewHint.Text = "上の「範囲」でボリュームかフォルダを決めると、その中をフォルダごとに見られます\n" +
                                  "（メイン画面のツリーで右クリック →「ここの重複・バックアップを調べる…」でも開けます）";
            return;
        }
        var rootName = scope.RelPath.Length == 0 ? scope.Label : scope.RelPath[(scope.RelPath.LastIndexOf('\\') + 1)..];
        var root = CopyTreeNode.Build(scope, _repo.ScopeDirs(scope), _repo.DirCopyStats(_filter), rootName);
        if (root == null || root.Files == 0)
        {
            FolderViewHint.Text = "範囲の中に、条件に合うファイルがありません";
            return;
        }
        FolderViewHint.Visibility = Visibility.Collapsed;
        FolderViewSummary.Text = $"「{scope.Label}」のファイル {root.Files:N0}：別ボリュームにコピーあり {root.OtherVolume:N0}　" +
                                 $"同じボリューム内だけ {root.SameVolumeOnly:N0}　コピー無し {root.NoCopy:N0}　部分ハッシュ未計算 {root.Pending:N0}" +
                                 (_filter.InsideOnly ? "（範囲の中どうしで比べています）" : "");
        // 読み直す前に見ていたフォルダを選び直す
        var target = (prevPath != null ? root.Find(prevPath) : null) ?? root;
        target.IsSelected = true;
        ScopeTree.ItemsSource = new[] { root };
        ShowDirFiles(target);
    }

    private void ShowDirFiles(CopyTreeNode node)
    {
        if (_filter.Scope is not { } scope) return;
        _selectedNode = node;
        var withSub = WithSubBox.IsChecked == true;
        const int limit = 5000;
        var list = _repo.DirFileCopies(scope.VolumeId, node.RelPath, node.DirId, withSub, _filter, limit);
        var shown = CopyStateFilter.SelectedIndex switch
        {
            1 => list.Where(f => f.State == CopyState.None).ToList(),
            2 => list.Where(f => f.State == CopyState.SameVolume).ToList(),
            3 => list.Where(f => f.State == CopyState.OtherVolume).ToList(),
            4 => list.Where(f => f.State == CopyState.Pending).ToList(),
            _ => list,
        };
        if (withSub)
        {
            var cut = node.RelPath.Length == 0 ? 0 : node.RelPath.Length + 1;
            shown = shown.Select(f => f with { SubPath = f.Hit.DirRel.Length > cut ? f.Hit.DirRel[cut..] : "（直下）" }).ToList();
        }
        DirFilesFolderColumn.Visibility = withSub ? Visibility.Visible : Visibility.Collapsed;
        DirFilesGrid.ItemsSource = shown;
        CopiesGrid.ItemsSource = null;
        ProgressText.Text = $"{node.Name}: {shown.Count:N0} ファイル" +
                            (list.Count >= limit ? $"（多いので先頭 {limit:N0} 件から）" : "") +
                            (!withSub && node.Children.Count > 0 && list.Count == 0 ? "（直下にはファイルがありません。「下のフォルダのファイルも並べる」で配下も出せます）" : "");
    }

    private void ScopeTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is CopyTreeNode n && n != _selectedNode) ShowDirFiles(n);
    }

    private void ScopeTree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_filter.Scope is { } scope && ScopeTree.SelectedItem is CopyTreeNode n && e.OriginalSource is DependencyObject src &&
            ItemsControl.ContainerFromElement(ScopeTree, src) != null)
            _jumpToFolder(scope.VolumeId, n.RelPath);
    }

    private void FolderView_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && _selectedNode != null) ShowDirFiles(_selectedNode);
    }

    private void DirFilesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => CopiesGrid.ItemsSource = DirFilesGrid.SelectedItem is FileCopyInfo { QuickHash: { } qh, Copies: > 0 } f
            ? _repo.GroupMembers(f.Hit.Size, qh, _filter.Scope, _filter.InsideOnly).OrderBy(h => h.FileId == f.Hit.FileId ? 0 : 1).ToList()
            : null;

    private void DirFiles_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DirFilesGrid.SelectedItem is FileCopyInfo f) _jumpToFile(f.Hit);
    }

    private void Copies_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CopiesGrid.SelectedItem is FileHit h) _jumpToFile(h);
    }

    private async void FolderQuick_Click(object sender, RoutedEventArgs e)
    {
        if (_filter.Scope is not { } scope || _selectedNode is not { } node)
        {
            ProgressText.Text = "上の「範囲」を決めて、左のツリーでフォルダを選んでください";
            return;
        }
        var label = $"{scope.Label} \\{node.RelPath}";
        var targets = _repo.PendingQuickHash(_volumes.OnlineMounts(), 1, new DupScope(scope.VolumeId, node.RelPath, label));
        if (targets.Count == 0)
        {
            ProgressText.Text = $"「{node.Name}」に関係する、部分ハッシュを計算するファイルはありません（接続中のボリュームは計算済み）";
            return;
        }
        await RunHash(targets, full: false, $"部分ハッシュ {targets.Count:N0} ファイル");
    }

    // ---- フォルダの重複 ----

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs? e)
    {
        if (e != null && e.OriginalSource != Tabs) return;
        if (_rendered) LoadCurrentTab();
    }

    private void LoadFolderGroups()
    {
        FolderGroupsGrid.ItemsSource = _repo.FolderGroups(_filter);
        FolderMembersGrid.ItemsSource = null;
    }

    private void FolderGroupsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => FolderMembersGrid.ItemsSource = FolderGroupsGrid.SelectedItem is FolderGroup g
            ? _repo.FolderMembers(g.Signature, _filter.Scope, _filter.InsideOnly) : null;

    private void FolderMembers_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FolderMembersGrid.SelectedItem is FolderHit f) _jumpToFolder(f.VolumeId, f.RelPath);
    }

    // ---- バックアップの無いファイル ----

    private void LoadUnique()
    {
        var list = _repo.UniqueSummaries(_filter);
        UniqueGrid.ItemsSource = list;
        UniqueFilesGrid.ItemsSource = null;
        // 範囲を決めているときは1つしか無いので、すぐ中身を出す
        if (list.Count == 1) UniqueGrid.SelectedIndex = 0;
    }

    private void UniqueGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UniqueFilesGrid.ItemsSource = UniqueGrid.SelectedItem is UniqueSummary u ? _repo.UniqueFiles(u.VolumeId, _filter) : null;

    private void UniqueFiles_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (UniqueFilesGrid.SelectedItem is FileHit h) _jumpToFile(h);
    }
}
