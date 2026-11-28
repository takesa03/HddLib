using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using HddLib.Data;

namespace HddLib.App;

/// <summary>直近のスキャンで飛ばしたフォルダ（アクセス拒否など）の一覧。中の記録は前回のまま残っている。</summary>
public sealed class ErrorsWindow : Window
{
    public ErrorsWindow(IReadOnlyList<ScanErrorRow> rows)
    {
        Title = $"飛ばしたフォルダ（{rows.Count:N0} 件）";
        Width = 900;
        Height = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)Application.Current.Resources["BackgroundBrush"];

        var grid = new DataGrid { ItemsSource = rows };
        grid.Columns.Add(new DataGridTextColumn { Header = "ボリューム", Binding = new Binding(nameof(ScanErrorRow.VolumeName)), Width = 160 });
        grid.Columns.Add(new DataGridTextColumn { Header = "フォルダ", Binding = new Binding(nameof(ScanErrorRow.FullPath)), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "理由", Binding = new Binding(nameof(ScanErrorRow.Message)), Width = new DataGridLength(3, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "日時", Binding = new Binding(nameof(ScanErrorRow.At)) { Converter = new UtcTextToLocalConverter() }, Width = 120 });

        var note = new TextBlock
        {
            Text = "読めなかったフォルダの中の記録は、消さずに前回のスキャン時点のまま残しています。",
            Margin = new Thickness(8),
            Foreground = (System.Windows.Media.Brush)Application.Current.Resources["TextSecondaryBrush"],
        };
        var dock = new DockPanel();
        DockPanel.SetDock(note, Dock.Top);
        dock.Children.Add(note);
        dock.Children.Add(grid);
        Content = dock;
    }
}
