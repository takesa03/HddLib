using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    private CancellationTokenSource? _cts;
    private bool _foldersLoaded, _uniqueLoaded;

    public DuplicatesWindow(CatalogDb db, Action<FileHit> jumpToFile, Action<long, string> jumpToFolder)
    {
        InitializeComponent();
        _db = db;
        _repo = new DuplicateRepository(db);
        _volumes = new VolumeRepository(db);
        _jumpToFile = jumpToFile;
        _jumpToFolder = jumpToFolder;
        Loaded += (_, _) => LoadFileGroups();
        Closing += (_, _) => _cts?.Cancel();
    }

    /// <summary>スキャンや除外のあとに、表示している内容を読み直す。</summary>
    public void Reload()
    {
        _foldersLoaded = _uniqueLoaded = false;
        LoadFileGroups();
        Tabs_SelectionChanged(this, null);
    }

    // ---- ファイルの重複 ----

    private void LoadFileGroups()
    {
        var mode = GroupFilter.SelectedIndex;
        var groups = _repo.FileGroups(crossVolumeOnly: mode == 2, sameVolumeOnly: mode == 1);
        GroupsGrid.ItemsSource = groups;
        MembersGrid.ItemsSource = null;

        var sum = _repo.Summary(_volumes.OnlineMounts());
        FileSummary.Text = $"重複のまとまり {sum.Groups:N0} 件  無駄な容量 {VolumeRepository.FormatSize(sum.Wasted)}" +
                           $"（うち同じボリューム内 {VolumeRepository.FormatSize(sum.SameVolumeWasted)}）" +
                           (sum.PendingOffline > 0 ? $"  未接続のため部分ハッシュを計算できていないもの {sum.PendingOffline:N0} 件" : "") +
                           (groups.Count >= 2000 ? "  （上位 2,000 件を表示）" : "");
    }

    private void GroupFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) LoadFileGroups();
    }

    private void GroupsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => MembersGrid.ItemsSource = GroupsGrid.SelectedItem is DuplicateGroup g ? _repo.GroupMembers(g.Size, g.QuickHash) : null;

    private async void Quick_Click(object sender, RoutedEventArgs e)
    {
        var targets = _repo.PendingQuickHash(_volumes.OnlineMounts());
        if (targets.Count == 0)
        {
            ProgressText.Text = "部分ハッシュを計算するファイルはありません（接続中のボリュームはすべて計算済み）";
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
            MessageBox.Show(this, $"{targets.Count:N0} ファイル {VolumeRepository.FormatSize(bytes)} を読みます。目安 {est:h\\:mm\\:ss}（途中でキャンセルできます）。始めますか？",
                "全体ハッシュ", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        await RunHash(targets, full: true, $"全体ハッシュ {targets.Count:N0} ファイル {VolumeRepository.FormatSize(bytes)}");
    }

    private async Task RunHash(IReadOnlyList<HashTarget> targets, bool full, string title)
    {
        QuickButton.IsEnabled = FullButton.IsEnabled = false;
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
            QuickButton.IsEnabled = FullButton.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
            _cts.Dispose();
            _cts = null;
        }
        _uniqueLoaded = false;
        LoadFileGroups();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void Members_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (MembersGrid.SelectedItem is FileHit h) _jumpToFile(h);
    }

    // ---- フォルダの重複 ----

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs? e)
    {
        if (e != null && e.OriginalSource != Tabs) return;
        if (Tabs.SelectedIndex == 1 && !_foldersLoaded)
        {
            _foldersLoaded = true;
            FolderGroupsGrid.ItemsSource = _repo.FolderGroups();
            FolderMembersGrid.ItemsSource = null;
        }
        else if (Tabs.SelectedIndex == 2 && !_uniqueLoaded)
        {
            _uniqueLoaded = true;
            Cursor = Cursors.Wait;
            try
            {
                UniqueGrid.ItemsSource = _repo.UniqueSummaries();
                UniqueFilesGrid.ItemsSource = null;
            }
            finally
            {
                Cursor = null;
            }
        }
    }

    private void FolderGroupsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => FolderMembersGrid.ItemsSource = FolderGroupsGrid.SelectedItem is FolderGroup g ? _repo.FolderMembers(g.Signature) : null;

    private void FolderMembers_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FolderMembersGrid.SelectedItem is FolderHit f) _jumpToFolder(f.VolumeId, f.RelPath);
    }

    // ---- バックアップの無いファイル ----

    private void UniqueGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UniqueFilesGrid.ItemsSource = UniqueGrid.SelectedItem is UniqueSummary u ? _repo.UniqueFiles(u.VolumeId) : null;

    private void UniqueFiles_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (UniqueFilesGrid.SelectedItem is FileHit h) _jumpToFile(h);
    }
}
