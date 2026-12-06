using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace HddLib.App;

/// <summary>
/// MessageBox.Show の代わり（Windows 標準のメッセージボックスはダークモードにならないため）。
/// 引数と戻り値は MessageBox.Show と同じ形。SynScanControl の DarkMessageBox と同じ振る舞い：
/// Ctrl+C で本文をコピー、アイコンに合わせたシステムの音、既定ボタンと Esc の扱いは標準どおり。
/// </summary>
public static class DarkMessageBox
{
    public static MessageBoxResult Show(string text, string caption = "",
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None)
        => Show(null, text, caption, buttons, image, defaultResult);

    public static MessageBoxResult Show(Window? owner, string text, string caption = "",
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        owner ??= Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                  ?? (Application.Current?.MainWindow is { IsLoaded: true } m ? m : null);
        var dlg = new DarkMessageWindow(text ?? "", caption ?? "", buttons, image, defaultResult);
        if (owner != null && owner.IsLoaded && owner != dlg) dlg.Owner = owner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.ShowDialog();
        return dlg.Result;
    }

    private sealed class DarkMessageWindow : Window
    {
        public MessageBoxResult Result { get; private set; }
        private readonly string _text, _caption;

        public DarkMessageWindow(string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
        {
            _text = text;
            _caption = caption;
            Title = caption;
            SizeToContent = SizeToContent.WidthAndHeight;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = Res("BackgroundBrush", Brushes.Black);
            Foreground = Res("TextPrimaryBrush", Brushes.White);
            FontFamily = new FontFamily("Segoe UI, Yu Gothic UI");
            FontSize = 13;
            // 描画前の白いちらつきを防ぐ
            SourceInitialized += (_, _) =>
            {
                if (PresentationSource.FromVisual(this) is HwndSource src)
                    src.CompositionTarget.BackgroundColor = Color.FromRgb(0x1E, 0x1E, 0x1E);
            };

            // 本文（アイコン + 文）
            var body = new DockPanel { Margin = new Thickness(18, 18, 22, 14) };
            if (IconFor(image) is { } icon)
            {
                var img = new Image { Source = icon, Width = 32, Height = 32, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top };
                DockPanel.SetDock(img, Dock.Left);
                body.Children.Add(img);
            }
            body.Children.Add(new TextBlock
            {
                Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 560, MinWidth = 220,
                VerticalAlignment = VerticalAlignment.Center,
            });

            // ボタン（右寄せ）
            var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12, 0, 12, 12) };
            var list = ButtonsFor(buttons);
            var made = new List<Button>();
            foreach (var (label, result) in list)
            {
                var b = new Button { Content = label, MinWidth = 96, MinHeight = 30, Padding = new Thickness(12, 2, 12, 2), Margin = new Thickness(6, 0, 0, 0) };
                b.Click += (_, _) => { Result = result; DialogResult = true; };
                made.Add(b);
                bar.Children.Add(b);
            }
            var defIdx = Math.Max(0, list.FindIndex(x => x.Result == defaultResult));
            made[defIdx].IsDefault = true;
            // Esc: 標準と同じく「キャンセル」があればそれ、OK だけなら OK。はい/いいえ は Esc で閉じない
            var cancelIdx = list.FindIndex(x => x.Result == MessageBoxResult.Cancel);
            if (cancelIdx < 0 && list.Count == 1) cancelIdx = 0;
            if (cancelIdx >= 0) made[cancelIdx].IsCancel = true;
            // × で閉じたとき（標準と同じ戻り値）
            Result = cancelIdx >= 0 ? list[cancelIdx].Result : MessageBoxResult.None;
            Closing += (_, e) =>
            {
                if (DialogResult != true && cancelIdx < 0) e.Cancel = true; // はい/いいえ は × でも閉じない
            };

            var root = new StackPanel();
            root.Children.Add(body);
            root.Children.Add(bar);
            Content = root;

            Loaded += (_, _) => { made[defIdx].Focus(); PlaySound(image); };
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                {
                    // 標準のメッセージボックスと同じ形でコピーする
                    try
                    {
                        Clipboard.SetText("---------------------------\r\n" + _caption + "\r\n---------------------------\r\n" +
                                          _text.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n---------------------------");
                    }
                    catch { }
                    e.Handled = true;
                }
            };
        }

        private static Brush Res(string key, Brush fallback) =>
            Application.Current?.TryFindResource(key) as Brush ?? fallback;

        private static ImageSource? IconFor(MessageBoxImage image)
        {
            // Windows 標準のアイコン（IDI_HAND / IDI_QUESTION / IDI_EXCLAMATION / IDI_ASTERISK）
            int id = image switch
            {
                MessageBoxImage.Error => 32513,       // Hand / Stop も同じ値
                MessageBoxImage.Question => 32514,
                MessageBoxImage.Warning => 32515,     // Exclamation も同じ値
                MessageBoxImage.Information => 32516, // Asterisk も同じ値
                _ => 0,
            };
            if (id == 0) return null;
            var h = LoadIcon(IntPtr.Zero, (IntPtr)id);
            return h == IntPtr.Zero ? null
                : Imaging.CreateBitmapSourceFromHIcon(h, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

        private static void PlaySound(MessageBoxImage image)
        {
            try
            {
                switch (image)
                {
                    case MessageBoxImage.Error: SystemSounds.Hand.Play(); break;
                    case MessageBoxImage.Warning: SystemSounds.Exclamation.Play(); break;
                    case MessageBoxImage.Question: SystemSounds.Question.Play(); break;
                    case MessageBoxImage.Information: SystemSounds.Asterisk.Play(); break;
                    default: SystemSounds.Beep.Play(); break;
                }
            }
            catch { }
        }

        private static List<(string Label, MessageBoxResult Result)> ButtonsFor(MessageBoxButton b) => b switch
        {
            MessageBoxButton.OKCancel => [("OK", MessageBoxResult.OK), ("キャンセル", MessageBoxResult.Cancel)],
            MessageBoxButton.YesNo => [("はい", MessageBoxResult.Yes), ("いいえ", MessageBoxResult.No)],
            MessageBoxButton.YesNoCancel => [("はい", MessageBoxResult.Yes), ("いいえ", MessageBoxResult.No), ("キャンセル", MessageBoxResult.Cancel)],
            _ => [("OK", MessageBoxResult.OK)],
        };
    }
}
