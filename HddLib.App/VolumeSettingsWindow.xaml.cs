using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using HddLib.Core.Scanning;
using HddLib.Core.Settings;
using HddLib.Core.Volumes;
using HddLib.Data;

namespace HddLib.App;

/// <summary>ボリュームの表示名・保管場所・スキャン対象フォルダ・除外設定を編集する。</summary>
public partial class VolumeSettingsWindow : Window
{
    private readonly VolumeRepository _repo;
    private readonly VolumeRecord _volume;
    private readonly bool _online;
    private readonly ObservableCollection<RootItem> _roots = new();
    private readonly List<PresetItem> _presets;
    private readonly List<string> _removedRoots = new();

    public VolumeSettingsWindow(VolumeRepository repo, VolumeRecord volume, ExcludeSettings exclude, bool online)
    {
        InitializeComponent();
        _repo = repo;
        _volume = volume;
        _online = online;

        Info.Text = $"{volume.Label} {volume.FileSystem} {(volume.TotalBytes is long t ? VolumeRepository.FormatSize(t) : "")} {volume.DiskModel}\n" +
                    $"識別: {MethodLabel(volume.IdMethod)}  {(online ? "接続中: " : "未接続 最後の場所: ")}{volume.LastMount}\n" +
                    $"登録日: {UtcTextToLocalConverter.Format(volume.RegisteredAt)}  最終調査日: {UtcTextToLocalConverter.Format(volume.LastScannedAt)}";
        NameBox.Text = volume.DisplayName;
        LocationBox.Text = volume.LocationNote ?? "";

        foreach (var r in repo.Roots(volume.Id)) _roots.Add(new RootItem(r.RelPath, r.Enabled, r.LastScannedAt, r.Id));
        RootsList.ItemsSource = _roots;
        AddRootButton.IsEnabled = online;
        if (!online) AddRootButton.ToolTip = "ボリュームがつながっているときに追加できます";

        _presets = exclude.Presets.Where(p => p.Enabled)
            .Select(p => new PresetItem(p.Name) { Enabled = !volume.DisabledPresets.Contains(p.Name, StringComparer.OrdinalIgnoreCase) })
            .ToList();
        PresetsList.ItemsSource = _presets;
        RulesBox.Text = string.Join(Environment.NewLine, volume.ExtraRules);
    }

    private static string MethodLabel(IdMethod m) => m switch
    {
        IdMethod.IdFile => "ID ファイル",
        IdMethod.Fingerprint => "シリアル番号（ID ファイルを書けない場所）",
        _ => "UNC パス（ID ファイルを書けない共有）",
    };

    private void AddRoot_Click(object sender, RoutedEventArgs e)
    {
        if (!_online || _volume.LastMount == null) return;
        var dlg = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = _volume.LastMount, Title = "スキャン対象に加えるフォルダ" };
        if (dlg.ShowDialog(this) != true) return;
        var loc = VolumeIdentifier.Locate(dlg.FolderName);
        if (!loc.RootPath.Equals(_volume.LastMount, StringComparison.OrdinalIgnoreCase))
        {
            DarkMessageBox.Show(this, $"このボリューム（{_volume.LastMount}）の中のフォルダを選んでください。", "HddLib");
            return;
        }
        if (_roots.Any(r => r.RelPath.Equals(loc.RelPath, StringComparison.OrdinalIgnoreCase))) return;
        _roots.Add(new RootItem(loc.RelPath, true, null, null));
    }

    private void RemoveRoot_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not RootItem r) return;
        _roots.Remove(r);
        if (r.Id != null) _removedRoots.Add(r.RelPath);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var rules = RulesBox.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var bad = rules.Select(r => (r, err: ExcludeRuleSet.Validate(r))).Where(x => x.err != null).ToList();
        if (bad.Count > 0)
        {
            RulesError.Text = string.Join("\n", bad.Select(b => $"{b.r}: {b.err}"));
            return;
        }
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            DarkMessageBox.Show(this, "表示名を入れてください。", "HddLib");
            return;
        }
        if (_roots.Count(r => r.Enabled) == 0 &&
            DarkMessageBox.Show(this, "有効なスキャン対象フォルダがありません。このままだとスキャンしても何も調べません。保存しますか？", "HddLib",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _repo.UpdateInfo(_volume.Id, name, LocationBox.Text.Trim() is { Length: > 0 } loc ? loc : null);
        _repo.UpdateExcludeOverrides(_volume.Id, _presets.Where(p => !p.Enabled).Select(p => p.Name), rules);
        foreach (var rel in _removedRoots) _repo.RemoveRoot(_volume.Id, rel);
        foreach (var r in _roots)
        {
            if (r.Id == null) _repo.AddRoot(_volume.Id, r.RelPath);
            var saved = _repo.Roots(_volume.Id).FirstOrDefault(x => x.RelPath.Equals(r.RelPath, StringComparison.OrdinalIgnoreCase));
            if (saved != null && saved.Enabled != r.Enabled) _repo.SetRootEnabled(saved.Id, r.Enabled);
        }
        DialogResult = true;
    }

    public sealed partial class RootItem(string relPath, bool isEnabled, string? lastScanned, long? id) : ObservableObject
    {
        public string RelPath { get; } = relPath;
        public long? Id { get; } = id;
        [ObservableProperty] private bool enabled = isEnabled;
        public string Display => RelPath.Length == 0 ? "(ドライブ全体)" : "\\" + RelPath;
        public string LastScanned => Id == null ? "  （追加）" : "  最終調査日 " + UtcTextToLocalConverter.Format(lastScanned);
    }

    public sealed partial class PresetItem(string name) : ObservableObject
    {
        public string Name { get; } = name;
        [ObservableProperty] private bool enabled;
    }
}
