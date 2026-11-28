using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using HddLib.Core.Volumes;
using HddLib.Data;

namespace HddLib.App;

/// <summary>ネットワークの PC・NAS の共有を調べて、スキャンするものを選ぶ。</summary>
public partial class HostWindow : Window
{
    private readonly VolumeRepository _volumes;

    public HostWindow(VolumeRepository volumes)
    {
        InitializeComponent();
        _volumes = volumes;
        Loaded += (_, _) => HostBox.Focus();
    }

    /// <summary>選ばれた共有の UNC パス（閉じたあとに呼び出し側がスキャンする）。</summary>
    public IReadOnlyList<string> SelectedPaths { get; private set; } = Array.Empty<string>();

    private async void List_Click(object sender, RoutedEventArgs e)
    {
        var host = HostBox.Text.Trim();
        Message.Text = "調べています…";
        SharesList.ItemsSource = null;
        try
        {
            // 応答の無い PC で画面が止まらないよう別スレッドで
            var shares = await Task.Run(() => NetShares.List(host));
            var known = _volumes.All().Where(v => v.Kind == MediaKind.Network && v.LastMount != null)
                .Select(v => v.LastMount!.TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            SharesList.ItemsSource = shares.Select(s => new ShareItem(s, known.Contains(s.UncPath))).ToList();
            Message.Text = shares.Count == 0 ? "ファイル共有が見つかりませんでした" : "";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            Message.Text = ex.Message;
        }
    }

    private void Scan_Click(object sender, RoutedEventArgs e)
    {
        SelectedPaths = (SharesList.ItemsSource as IEnumerable<ShareItem> ?? Array.Empty<ShareItem>())
            .Where(i => i.Selected).Select(i => i.Share.UncPath).ToList();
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
        public string Note => (registered ? "  （登録済み・選ぶと再スキャン）" : "") + (Share.Remark is { } r ? "  " + r : "");
        [ObservableProperty] private bool selected = !registered;
    }
}
