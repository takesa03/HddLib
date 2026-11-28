using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using HddLib.Core.Volumes;
using HddLib.Data;

namespace HddLib.App;

/// <summary>ネットワークの PC・NAS の共有を調べて、スキャンするものを選ぶ。隠し共有は名前を入れて追加できる。</summary>
public partial class HostWindow : Window
{
    private readonly VolumeRepository _volumes;
    private readonly ObservableCollection<ShareItem> _items = new();

    public HostWindow(VolumeRepository volumes)
    {
        InitializeComponent();
        _volumes = volumes;
        SharesList.ItemsSource = _items;
        Loaded += (_, _) => HostBox.Focus();
    }

    /// <summary>選ばれた共有の UNC パス（閉じたあとに呼び出し側がスキャンする）。</summary>
    public IReadOnlyList<string> SelectedPaths { get; private set; } = Array.Empty<string>();

    private HashSet<string> KnownShares() => _volumes.All().Where(v => v.Kind == MediaKind.Network && v.LastMount != null)
        .Select(v => v.LastMount!.TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private void IncludeHidden_Click(object sender, RoutedEventArgs e)
    {
        if (HostBox.Text.Trim().Length > 0) List_Click(sender, e);
    }

    private async void List_Click(object sender, RoutedEventArgs e)
    {
        var host = HostBox.Text.Trim();
        bool hidden = IncludeHidden.IsChecked == true;
        Message.Text = "調べています…";
        // 手で追加したものは残して、一覧から得たものだけ入れ替える
        foreach (var it in _items.Where(i => !i.Manual).ToList()) _items.Remove(it);
        try
        {
            // 応答の無い PC で画面が止まらないよう別スレッドで
            var shares = await Task.Run(() => NetShares.List(host, hidden));
            var known = KnownShares();
            foreach (var s in shares.Where(s => !_items.Any(i => i.Share.UncPath.Equals(s.UncPath, StringComparison.OrdinalIgnoreCase))))
                _items.Add(new ShareItem(s, known.Contains(s.UncPath)));
            Message.Text = shares.Count == 0
                ? "ファイル共有が見つかりませんでした。隠し共有なら「共有名を手で追加」に名前を入れてください"
                : "";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            Message.Text = ex.Message;
        }
    }

    /// <summary>一覧に出ない隠し共有などを名前で追加する（つながるか確かめてから）。</summary>
    private async void AddManual_Click(object sender, RoutedEventArgs e)
    {
        var host = HostBox.Text.Trim().TrimStart('\\');
        var name = ManualBox.Text.Trim().Trim('\\');
        // \\pc\share\sub のように書かれたら、PC 名と共有名を取り出す
        if (name.Contains('\\'))
        {
            var parts = name.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (ManualBox.Text.Trim().StartsWith(@"\\", StringComparison.Ordinal) && parts.Length >= 2)
            {
                host = parts[0];
                HostBox.Text = host;
                name = parts[1];
            }
            else name = parts[0];
        }
        if (host.Length == 0 || name.Length == 0)
        {
            Message.Text = "PC 名と共有名を入れてください（例: PC 名 lenovo、共有名 Data$）";
            return;
        }
        var share = new NetShare(host, name, null);
        if (_items.Any(i => i.Share.UncPath.Equals(share.UncPath, StringComparison.OrdinalIgnoreCase)))
        {
            Message.Text = $"{share.UncPath} はもう一覧にあります";
            return;
        }
        Message.Text = $"{share.UncPath} を確かめています…";
        if (!await Task.Run(() => NetShares.Exists(host, name)))
        {
            Message.Text = $"{share.UncPath} につながりませんでした。名前とアクセス権を確認してください（管理共有 C$ などは管理者の資格情報が必要です）";
            return;
        }
        _items.Add(new ShareItem(share, KnownShares().Contains(share.UncPath)) { Manual = true });
        ManualBox.Text = "";
        Message.Text = $"{share.UncPath} を追加しました";
    }

    private void Scan_Click(object sender, RoutedEventArgs e)
    {
        SelectedPaths = _items.Where(i => i.Selected).Select(i => i.Share.UncPath).ToList();
        if (SelectedPaths.Count == 0)
        {
            Message.Text = "スキャンする共有にチェックを付けてください";
            return;
        }
        DialogResult = true;
    }

    public sealed partial class ShareItem(NetShare share, bool registered) : ObservableObject
    {
        public NetShare Share { get; } = share;
        public bool CanSelect => true;
        public bool Manual { get; init; }
        public string Note => (Manual ? "  （手で追加）" : "") + (registered ? "  （登録済み・選ぶと再スキャン）" : "") + (Share.Remark is { } r ? "  " + r : "");
        [ObservableProperty] private bool selected = !registered;
    }
}
