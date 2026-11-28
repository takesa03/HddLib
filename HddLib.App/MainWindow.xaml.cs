using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using HddLib.Data;

namespace HddLib.App;

public partial class MainWindow : Window
{
    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

    private readonly MainViewModel _vm;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        var ver = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Title = $"HddLib {ver?.Split('+')[0]}";
        _vm.JumpedToItem += item =>
        {
            if (item != null) Dispatcher.BeginInvoke(() => ItemsGrid.ScrollIntoView(item));
        };
        // Ctrl+F で検索欄へ
        InputBindings.Add(new KeyBinding(new RelayAction(() => { SearchBox.Focus(); SearchBox.SelectAll(); }), Key.F, ModifierKeys.Control));
        SearchBox.KeyDown += (_, e) => { if (e.Key == Key.Escape) _vm.SearchText = ""; };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // USB ドライブの抜き差しを受け取り、接続状態とドライブレターを調べ直す
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DEVICECHANGE && (wParam.ToInt32() is DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE))
            _vm.OnDevicesChanged();
        return IntPtr.Zero;
    }

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is TreeNode n) _vm.SelectedNode = n;
    }

    /// <summary>右クリックした項目を選んでからメニューを出す（エクスプローラーと同じ）。</summary>
    private void Tree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindParent<TreeViewItem>(e.OriginalSource as DependencyObject);
        if (item != null)
        {
            item.IsSelected = true;
            item.Focus();
        }
    }

    /// <summary>検索結果ではツリーのその場所へ、フォルダ表示ではエクスプローラーで表示。</summary>
    private void Items_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindParent<DataGridRow>(e.OriginalSource as DependencyObject)?.Item is not FileHit hit) return;
        if (_vm.SearchText.Trim().Length > 0 || _vm.IncludeSubfolders) _vm.JumpToItemCommand.Execute(hit);
        else _vm.RevealItemCommand.Execute(hit);
    }

    private void Items_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _vm.SelectedItem is { } hit)
        {
            _vm.RevealItemCommand.Execute(hit);
            e.Handled = true;
        }
    }

    /// <summary>.hddlib をドロップしたら取り込む。</summary>
    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        foreach (var f in files.Where(f => f.EndsWith(CatalogExchange.Extension, StringComparison.OrdinalIgnoreCase)))
            _vm.ImportFile(f);
    }

    private void Copies_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CopiesList.SelectedItem is FileHit hit) _vm.JumpToItemCommand.Execute(hit);
    }

    private static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null && d is not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    private sealed class RelayAction(Action action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
    }
}
