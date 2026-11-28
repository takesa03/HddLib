using System.Windows;
using HddLib.Core.Scanning;
using HddLib.Core.Settings;
using HddLib.Data;

namespace HddLib.App;

/// <summary>ボリューム別・種類別・大きいフォルダの統計。</summary>
public partial class StatsWindow : Window
{
    private const double BarMax = 220;

    public StatsWindow(CatalogDb db, ExtensionSettings extensions)
    {
        InitializeComponent();
        var stats = new StatsRepository(db);

        VolumesGrid.ItemsSource = stats.Volumes().Select(v => new
        {
            v.Name,
            Host = v.HostName ?? "（外付け）",
            v.CatalogSize,
            v.FileCount,
            v.Capacity,
            UsedText = v.Capacity != null ? $"{v.UsedRatio:P0}" : "",
            BarWidth = BarMax * v.UsedRatio,
            v.LastScannedAt,
        }).ToList();

        var filter = ExtensionFilter.FromSettings(extensions);
        var exts = stats.Extensions();
        var max = exts.Count > 0 ? exts.Max(e => e.Size) : 1;
        ExtGrid.ItemsSource = exts.Select(e => new
        {
            Category = filter.CategoryOf(e.Ext) ?? "（管理対象外にした種類）",
            e.Ext,
            e.Size,
            e.Count,
            BarWidth = max == 0 ? 0 : BarMax * e.Size / max,
        }).ToList();

        FoldersGrid.ItemsSource = stats.LargestFolders();
    }
}
