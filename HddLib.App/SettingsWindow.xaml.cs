using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using HddLib.Core.Scanning;
using HddLib.Core.Settings;
using HddLib.Data;

namespace HddLib.App;

/// <summary>管理対象の拡張子と、全体の除外プリセットを編集する。</summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsStore _store;
    private readonly ObservableCollection<CategoryItem> _categories = new();
    private readonly ObservableCollection<PresetItem> _presets = new();
    private readonly List<(string Ext, long Count, long Size)> _others;
    private PresetItem? _editing;
    private bool _loadingPreset;

    public SettingsWindow(SettingsStore store, CatalogDb db)
    {
        InitializeComponent();
        _store = store;
        _others = new SearchRepository(db).OtherExtensions(limit: 300).ToList();

        LoadExtensions(store.LoadExtensions());
        CategoriesList.ItemsSource = _categories;
        TargetCategory.ItemsSource = _categories;

        var ex = store.LoadExclude();
        LoadPresets(ex);
        PresetsList.ItemsSource = _presets;
        SkipHidden.IsChecked = ex.SkipHiddenFiles;
        QuickHashAfterScan.IsChecked = store.LoadApp().QuickHashAfterScan;
        RefreshOthers();
    }

    // ---- 拡張子 ----

    private void LoadExtensions(ExtensionSettings s)
    {
        _categories.Clear();
        foreach (var c in s.Categories) _categories.Add(CategoryItem.From(c));
        if (_categories.Count > 0) TargetCategory.SelectedIndex = 0;
    }

    /// <summary>管理対象外の一覧から、すでにどこかのカテゴリにある拡張子を除く。</summary>
    private void RefreshOthers()
    {
        var used = _categories.SelectMany(c => c.ParseExtensions()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        OthersGrid.ItemsSource = _others.Where(o => o.Ext.Length > 0 && !used.Contains(o.Ext))
            .Select(o => new OtherExt(o.Ext, o.Count, o.Size)).ToList();
    }

    private void AddCategory_Click(object sender, RoutedEventArgs e)
    {
        var c = new CategoryItem { Name = "新しいカテゴリ", Enabled = true };
        _categories.Add(c);
        TargetCategory.SelectedItem = c;
    }

    private void RemoveCategory_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not CategoryItem c) return;
        if (DarkMessageBox.Show(this, $"カテゴリ「{c.Name}」を削除しますか？", "設定", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        _categories.Remove(c);
        RefreshOthers();
    }

    private void ResetExtensions_Click(object sender, RoutedEventArgs e)
    {
        if (DarkMessageBox.Show(this, "管理対象の拡張子を最初の状態に戻しますか？", "設定", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        LoadExtensions(SettingsStore.DefaultExtensions());
        RefreshOthers();
    }

    private void AddOther_Click(object sender, RoutedEventArgs e)
    {
        if (TargetCategory.SelectedItem is not CategoryItem c)
        {
            Message.Text = "追加先のカテゴリを選んでください";
            return;
        }
        var exts = OthersGrid.SelectedItems.OfType<OtherExt>().Select(o => o.Ext).ToList();
        if (exts.Count == 0)
        {
            Message.Text = "下の一覧で、加えたい拡張子を選んでください（Ctrl・Shift で複数）";
            return;
        }
        c.ExtensionsText = string.Join(" ", c.ParseExtensions().Concat(exts).Distinct(StringComparer.OrdinalIgnoreCase));
        RefreshOthers();
        Message.Text = $"「{c.Name}」に {string.Join(", ", exts)} を加えました（保存すると反映）";
    }

    // ---- 除外プリセット ----

    private void LoadPresets(ExcludeSettings s)
    {
        _presets.Clear();
        foreach (var p in s.Presets) _presets.Add(new PresetItem { Name = p.Name, Enabled = p.Enabled, RulesText = string.Join(Environment.NewLine, p.Rules) });
        if (_presets.Count > 0) PresetsList.SelectedIndex = 0;
    }

    private void PresetsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _editing = PresetsList.SelectedItem as PresetItem;
        _loadingPreset = true;
        PresetName.Text = _editing?.Name ?? "";
        PresetRules.Text = _editing?.RulesText ?? "";
        PresetName.IsEnabled = PresetRules.IsEnabled = _editing != null;
        _loadingPreset = false;
        ValidateRules();
    }

    private void PresetName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loadingPreset && _editing != null) _editing.Name = PresetName.Text;
    }

    private void PresetRules_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loadingPreset && _editing != null) _editing.RulesText = PresetRules.Text;
        ValidateRules();
    }

    private bool ValidateRules()
    {
        var bad = _presets.SelectMany(p => p.Rules().Select(r => (p.Name, r, err: ExcludeRuleSet.Validate(r)))).Where(x => x.err != null).ToList();
        RulesError.Text = string.Join("\n", bad.Select(b => $"[{b.Name}] {b.r}: {b.err}"));
        return bad.Count == 0;
    }

    private void AddPreset_Click(object sender, RoutedEventArgs e)
    {
        var p = new PresetItem { Name = "新しいプリセット", Enabled = true };
        _presets.Add(p);
        PresetsList.SelectedItem = p;
        PresetRules.Focus();
    }

    private void RemovePreset_Click(object sender, RoutedEventArgs e)
    {
        if (_editing == null) return;
        if (DarkMessageBox.Show(this, $"プリセット「{_editing.Name}」を削除しますか？", "設定", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        _presets.Remove(_editing);
        if (_presets.Count > 0) PresetsList.SelectedIndex = 0;
    }

    private void ResetExclude_Click(object sender, RoutedEventArgs e)
    {
        if (DarkMessageBox.Show(this, "除外プリセットを最初の状態に戻しますか？", "設定", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        var d = SettingsStore.DefaultExclude();
        LoadPresets(d);
        SkipHidden.IsChecked = d.SkipHiddenFiles;
    }

    // ---- 保存 ----

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidateRules())
        {
            Message.Text = "除外ルールに書き方の誤りがあります（除外フォルダのタブを見てください）";
            return;
        }
        if (_categories.Any(c => string.IsNullOrWhiteSpace(c.Name)) || _presets.Any(p => string.IsNullOrWhiteSpace(p.Name)))
        {
            Message.Text = "名前が空のカテゴリかプリセットがあります";
            return;
        }

        _store.Save(new ExtensionSettings
        {
            Categories = _categories.Select(c =>
            {
                var exts = c.ParseExtensions().Concat(c.Candidates.Where(x => x.Selected).Select(x => x.Ext))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return new ExtensionCategory
                {
                    Name = c.Name.Trim(),
                    Enabled = c.Enabled,
                    Extensions = exts,
                    Candidates = c.Candidates.Where(x => !x.Selected && !exts.Contains(x.Ext, StringComparer.OrdinalIgnoreCase)).Select(x => x.Ext).ToList(),
                };
            }).ToList(),
        });
        _store.Save(new ExcludeSettings
        {
            SkipHiddenFiles = SkipHidden.IsChecked == true,
            Presets = _presets.Select(p => new ExcludePreset { Name = p.Name.Trim(), Enabled = p.Enabled, Rules = p.Rules().ToList() }).ToList(),
        });
        var app = _store.LoadApp();
        app.QuickHashAfterScan = QuickHashAfterScan.IsChecked == true;
        _store.Save(app);
        DialogResult = true;
    }

    // ---- 表示用 ----

    public sealed record OtherExt(string Ext, long Count, long Size);

    public sealed partial class CategoryItem : ObservableObject
    {
        [ObservableProperty] private string name = "";
        [ObservableProperty] private bool enabled = true;
        [ObservableProperty] private string extensionsText = "";
        public ObservableCollection<CandidateItem> Candidates { get; } = new();

        public override string ToString() => Name;   // 選択欄の表示

        public static CategoryItem From(ExtensionCategory c)
        {
            var item = new CategoryItem { Name = c.Name, Enabled = c.Enabled, ExtensionsText = string.Join(" ", c.Extensions) };
            foreach (var x in c.Candidates) item.Candidates.Add(new CandidateItem { Ext = x });
            return item;
        }

        public IEnumerable<string> ParseExtensions()
            => ExtensionsText.Split(new[] { ' ', ',', '、', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(ExtensionFilter.Normalize).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    public sealed partial class CandidateItem : ObservableObject
    {
        public string Ext { get; init; } = "";
        [ObservableProperty] private bool selected;
    }

    public sealed partial class PresetItem : ObservableObject
    {
        [ObservableProperty] private string name = "";
        [ObservableProperty] private bool enabled = true;
        public string RulesText { get; set; } = "";

        public IEnumerable<string> Rules()
            => RulesText.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);
    }
}
