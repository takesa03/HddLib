using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using HddLib.Data;

namespace HddLib.App;

/// <summary>Windows のイメージバックアップの一覧（どの PC のものが、いつ作られ、どこにあるか）。</summary>
public sealed class ImageBackupsWindow : Window
{
    public ImageBackupsWindow(IReadOnlyList<ImageBackup> rows, Action<long, string> jumpToFolder)
    {
        var sets = rows.Count(r => r.Readable);
        Title = $"イメージバックアップ（{rows.Select(r => r.Pc).Distinct(StringComparer.OrdinalIgnoreCase).Count():N0} 台・{sets:N0} 回分）";
        Width = 1100;
        Height = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.Resources["BackgroundBrush"];

        var grid = new DataGrid { ItemsSource = rows, ToolTip = "ダブルクリックでメイン画面のツリーのその場所を開く" };
        grid.Columns.Add(new DataGridTextColumn { Header = "PC", Binding = new Binding(nameof(ImageBackup.Pc)), Width = 150 });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "作成日時", Width = 140, SortMemberPath = nameof(ImageBackup.CreatedUtc),
            Binding = new Binding(nameof(ImageBackup.CreatedLocal)) { StringFormat = "yyyy/MM/dd HH:mm", TargetNullValue = "不明" },
        });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "サイズ", Width = 90, SortMemberPath = nameof(ImageBackup.Size),
            Binding = new Binding(nameof(ImageBackup.Size)) { Converter = new SizeConverter() },
            ElementStyle = new Style(typeof(TextBlock)) { Setters = { new Setter(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Right) } },
        });
        grid.Columns.Add(new DataGridTextColumn { Header = "ボリューム", Binding = new Binding(nameof(ImageBackup.VolumeName)), Width = 160 });
        grid.Columns.Add(new DataGridTextColumn { Header = "保管場所", Binding = new Binding(nameof(ImageBackup.LocationNote)), Width = 110 });
        grid.Columns.Add(new DataGridTextColumn { Header = "場所", Binding = new Binding(nameof(ImageBackup.FullPath)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "状態", Binding = new Binding(nameof(ImageBackup.State)), Width = 200,
            ElementStyle = new Style(typeof(TextBlock)) { Setters = { new Setter(TextBlock.ForegroundProperty, Application.Current.Resources["CautionBrush"]) } },
        });
        grid.MouseDoubleClick += (_, _) =>
        {
            if (grid.SelectedItem is ImageBackup b) jumpToFolder(b.VolumeId, b.RelPath);
        };

        var note = new TextBlock
        {
            Text = rows.Count == 0
                ? "カタログにイメージバックアップ（WindowsImageBackup フォルダ）は見つかりませんでした。"
                : "WindowsImageBackup フォルダの中の「Backup 日付 時刻」を1回分として並べています。" +
                  "「中を読めません」のものは、エクスプローラーでそのフォルダを開いてアクセスを許可してから、もう一度スキャンすると載ります。",
            Margin = new Thickness(8),
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
        };
        var dock = new DockPanel();
        DockPanel.SetDock(note, Dock.Top);
        dock.Children.Add(note);
        dock.Children.Add(grid);
        Content = dock;
    }
}
