using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Shalala;

internal sealed class KaraokeWindow : Window
{
    private static readonly Brush Ink = ColorBrush(0xfffaf0f3);
    private static readonly Brush Muted = ColorBrush(0xffcfb3c2);
    private static readonly Brush Accent = ColorBrush(0xffff9bbd);
    private static readonly Brush Edge = ColorBrush(0xff62394d);
    private static readonly Brush Selected = ColorBrush(0xff352032);
    private readonly Func<TimeSpan> position;
    private readonly Func<TimeSpan> duration;
    private readonly Action<TimeSpan> seek;
    private readonly Action toggle;
    private readonly StackPanel rows = new();
    private readonly TextBlock notice = new() { Foreground = Muted, FontSize = 13, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock clock = new() { Foreground = Muted, FontSize = 13 };
    private readonly ScrollViewer scroll;
    private readonly Button fullscreenButton;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly List<Border> lineViews = [];
    internal event Action<string, bool>? Imported;
    private Lyrics source;
    private Lyrics translation;
    private IReadOnlyList<LyricLine> lines = [];
    private TimeSpan renderedDuration;
    private int active = -1;
    private readonly CancellationTokenSource lifetime = new();
    private bool fullscreen;
    private WindowState previousState;
    private Rect previousBounds;

    internal KaraokeWindow(string title, string artist, string lyrics, string translation,
        Func<TimeSpan> position, Func<TimeSpan> duration, Action<TimeSpan> seek, Action toggle)
    {
        this.title = title;
        this.artist = artist;
        this.position = position;
        this.duration = duration;
        this.seek = seek;
        this.toggle = toggle;
        source = new Lyrics(lyrics);
        this.translation = new Lyrics(translation);
        Title = "Караоке · Shalala";
        Width = 900;
        Height = 680;
        MinWidth = 540;
        MinHeight = 370;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new LinearGradientBrush(Color.FromRgb(40, 22, 38), Color.FromRgb(18, 12, 21), 65);
        Foreground = Ink;
        FontFamily = new FontFamily("Segoe UI");
        UseLayoutRounding = true;

        var layout = new Grid { Margin = new Thickness(30, 25, 30, 22) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
        header.Children.Add(new TextBlock { Text = "КАРАОКЕ", Foreground = Accent, FontSize = 12, FontWeight = FontWeights.Bold });
        header.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = Ink,
            FontSize = 31,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 3, 0, 2)
        });
        if (!string.IsNullOrWhiteSpace(artist))
            header.Children.Add(new TextBlock { Text = artist, Foreground = Muted, FontSize = 15, TextTrimming = TextTrimming.CharacterEllipsis });
        layout.Children.Add(header);

        scroll = new ScrollViewer
        {
            Content = rows,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(14),
            Focusable = false
        };
        var panel = new Border
        {
            Background = ColorBrush(0xff170f1b),
            BorderBrush = Edge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Child = scroll
        };
        Grid.SetRow(panel, 1);
        layout.Children.Add(panel);

        var footer = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var status = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(clock, Dock.Right);
        clock.Margin = new Thickness(12, 0, 0, 0);
        status.Children.Add(clock);
        status.Children.Add(notice);
        footer.Children.Add(status);
        var actions = new WrapPanel();
        actions.Children.Add(MakeButton("Пауза / играть", (_, _) => this.toggle()));
        actions.Children.Add(MakeButton("Открыть текст", (_, _) => Import(false)));
        actions.Children.Add(MakeButton("Открыть перевод", (_, _) => Import(true)));
        var online = new CheckBox
        {
            Content = "Автопоиск в LRCLIB", Foreground = Muted, IsChecked = !File.Exists(DisabledPath),
            ToolTip = "При открытии караоке отправлять в LRCLIB только исполнителя и название",
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 12, 3)
        };
        online.Click += async (_, _) =>
        {
            try
            {
                if (online.IsChecked == true) File.Delete(DisabledPath);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(DisabledPath)!);
                    File.WriteAllText(DisabledPath, "off");
                }
            }
            catch (Exception) { notice.Text = "Не удалось сохранить настройку автопоиска."; }
            if (online.IsChecked == true) await LookupAsync();
        };
        actions.Children.Add(online);
        actions.Children.Add(search);
        search.Click += async (_, _) => await LookupAsync();
        header.Children.Add(origin);
        var menu = new ContextMenu();
        foreach (var (language, code) in new[] { ("С английского", "en"), ("С испанского", "es") })
        {
            var choice = new MenuItem { Header = language };
            choice.Click += async (_, _) => await TranslateAsync(code);
            menu.Items.Add(choice);
        }
        translate.Click += (_, _) => { menu.PlacementTarget = translate; menu.IsOpen = true; };
        actions.Children.Add(translate);
        fullscreenButton = MakeButton("На весь экран", (_, _) => ToggleFullscreen());
        fullscreenButton.ToolTip = "На весь экран (F11)";
        actions.Children.Add(fullscreenButton);
        footer.Children.Add(actions);
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);

        Content = layout;
        timer.Tick += (_, _) => Refresh();
        Loaded += async (_, _) =>
        {
            Rebuild();
            Refresh();
            timer.Start();
            if (online.IsChecked == true && !source.IsTimed) await LookupAsync();
            else if (!source.IsEmpty && this.translation.IsEmpty) await TranslateAsync("auto");
        };
        Closed += (_, _) => { timer.Stop(); lifetime.Cancel(); lifetime.Dispose(); };
        PreviewKeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case Key.F11:
                    ToggleFullscreen();
                    break;
                case Key.Escape when fullscreen:
                    ToggleFullscreen();
                    break;
                case Key.Space when e.OriginalSource is not Button:
                    if (!e.IsRepeat) this.toggle();
                    break;
                default:
                    return;
            }

            e.Handled = true;
        };
    }

    internal string Album { get; init; } = "";
    internal double Seconds { get; init; }
    private readonly string title, artist;
    private static readonly string DisabledPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shalala", "lyrics-offline");
    private readonly TextBlock origin = new() { Foreground = Accent, FontSize = 13, TextWrapping = TextWrapping.Wrap };
    private readonly Button translate = MakeButton("Перевести на русский", (_, _) => { });
    private readonly Button search = MakeButton("Найти текст", (_, _) => { });
    private string attribution = "";

    private async Task LookupAsync()
    {
        if (!search.IsEnabled || source.IsTimed) return;
        var before = source;
        var token = lifetime.Token;
        search.IsEnabled = false;
        try
        {
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
                origin.Text = "Для поиска нужны исполнитель и название трека.";
            else
            {
                origin.Text = "Ищу текст с таймкодами в LRCLIB…";
                var length = duration().TotalSeconds;
                var text = await OnlineLyrics.Find(artist, title, Album, length > 0 ? length : Seconds, token);
                if (token.IsCancellationRequested || source != before) return;
                var found = new Lyrics(text ?? "");
                if ((source.IsEmpty && !found.IsEmpty) || (!source.IsEmpty && found.IsTimed && SameWords(source, found)))
                {
                    source = found;
                    attribution = found.IsTimed ? "Текст и таймкоды · LRCLIB" : "Текст · LRCLIB";
                    origin.Text = attribution;
                    Rebuild();
                    Refresh();
                }
                else origin.Text = source.IsEmpty ? "В LRCLIB нет подходящего текста." : "Подходящих таймкодов в LRCLIB нет.";
            }
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested || source != before) return;
            origin.Text = "LRCLIB сейчас недоступен. Повторите поиск позже.";
        }
        finally { search.IsEnabled = !source.IsTimed; }
        if (!source.IsEmpty && translation.IsEmpty) await TranslateAsync("auto");
    }

    private static bool SameWords(Lyrics first, Lyrics second)
    {
        static IEnumerable<string> Words(Lyrics l) => l.WithTranslation(new Lyrics(""), TimeSpan.Zero)
            .Select(line => OnlineLyrics.Key(line.Text)).Where(line => line.Length > 0);
        return Words(first).SequenceEqual(Words(second));
    }

    private async Task TranslateAsync(string code)
    {
        if (source.IsEmpty) { notice.Text = "Сначала откройте текст песни."; return; }
        if (!translate.IsEnabled) return;
        var original = source;
        var previous = translation;
        translate.IsEnabled = false;
        var prior = notice.Text;
        notice.Text = "Перевожу на этом компьютере…";
        try
        {
            var text = await OfflineTranslation.Translate(lines.Select(l => l.Text).Where(s => s.Length > 0).ToArray(), code, lifetime.Token);
            if (source != original || translation != previous || !IsVisible) return;
            if (text.Length == 0) { notice.Text = prior; return; }
            translation = new Lyrics(text);
            Rebuild();
            Refresh();
            origin.Text = (attribution == "" ? "" : attribution + " · ") + "Машинный перевод";
        }
        catch (Exception)
        {
            if (source == original && translation == previous && IsVisible)
                notice.Text = "Перевод недоступен. Проверьте локальные модели или откройте готовый перевод.";
        }
        finally { translate.IsEnabled = true; }
    }

    private void Rebuild()
    {
        search.Visibility = source.IsTimed ? Visibility.Collapsed : Visibility.Visible;
        active = -1;
        renderedDuration = duration();
        lines = source.WithTranslation(translation, renderedDuration);
        rows.Children.Clear();
        lineViews.Clear();
        scroll.ScrollToTop();

        if (source.IsEmpty)
        {
            notice.Text = translation.IsEmpty ? "" : "Перевод загружен. Добавьте текст песни.";
            rows.Children.Add(new TextBlock
            {
                Text = "Добавьте текст песни",
                FontSize = 26,
                Foreground = Ink,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(16, 24, 16, 8)
            });
            rows.Children.Add(new TextBlock
            {
                Text = "Откройте LRC с метками времени или обычный TXT. Перевод можно добавить отдельным файлом.",
                FontSize = 16,
                Foreground = Muted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(16, 0, 16, 24)
            });
            return;
        }

        notice.Text = source.IsTimed
            ? "Нажмите на строку, чтобы перейти к ней"
            : renderedDuration > TimeSpan.Zero
                ? "Примерная синхронизация · нажмите на строку, чтобы перейти к ней"
                : "Примерная синхронизация появится, когда станет известна длительность";

        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var words = new StackPanel { Margin = new Thickness(15, 11, 15, 11) };
            words.Children.Add(new TextBlock
            {
                Text = line.Text.Length == 0 ? "♪" : line.Text,
                Foreground = Muted,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 25,
                FontWeight = FontWeights.SemiBold
            });
            if (line.Translation.Length > 0)
                words.Children.Add(new TextBlock
                {
                    Text = line.Translation,
                    Foreground = Muted,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 16,
                    Margin = new Thickness(0, 4, 0, 0)
                });

            var row = new Border
            {
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 2, 0, 2),
                Child = words
            };
            if (source.IsTimed || renderedDuration > TimeSpan.Zero)
            {
                row.Cursor = Cursors.Hand;
                row.MouseLeftButtonUp += (_, e) =>
                {
                    seek(TimeSpan.FromSeconds(line.Seconds));
                    Refresh();
                    e.Handled = true;
                };
            }

            lineViews.Add(row);
            rows.Children.Add(row);
        }
    }

    private void Refresh()
    {
        var current = position();
        var total = duration();
        clock.Text = $"{FormatTime(current)} / {FormatTime(total)}";
        if (!source.IsEmpty && !source.IsTimed && total != renderedDuration)
            Rebuild();
        if (lines.Count == 0 || !source.IsTimed && total <= TimeSpan.Zero) return;

        int left = 0;
        int right = lines.Count;
        while (left < right)
        {
            var middle = (left + right) / 2;
            if (lines[middle].Seconds <= current.TotalSeconds)
                left = middle + 1;
            else
                right = middle;
        }

        var next = left - 1;
        if (next == active) return;
        if (active >= 0) HighlightAt(active, false);
        active = next;
        if (active < 0)
        {
            scroll.ScrollToTop();
            return;
        }

        var row = lineViews[active];
        HighlightAt(active, true);
        // Layout can still be pending after loading new lyrics.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (active != next || next >= lineViews.Count || lineViews[next] != row) return;
            var top = row.TranslatePoint(new Point(), rows).Y;
            scroll.ScrollToVerticalOffset(Math.Max(0, top + (row.ActualHeight - scroll.ViewportHeight) / 2));
        });
    }

    private async void Import(bool translated)
    {
        var dialog = new OpenFileDialog
        {
            Title = translated ? "Открыть перевод" : "Открыть текст песни",
            Filter = "Файлы текста (*.lrc;*.txt)|*.lrc;*.txt",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            if (new FileInfo(dialog.FileName).Length > 262144) { notice.Text = "Выберите текст до 256 КБ."; return; }
            var text = File.ReadAllText(dialog.FileName);
            var imported = new Lyrics(text);
            if (imported.IsEmpty)
            {
                notice.Text = "В выбранном файле нет текста.";
                return;
            }

            Imported?.Invoke(text, translated);
            origin.Text = translated ? attribution : "";
            if (translated)
                translation = imported;
            else
            {
                attribution = "";
                source = imported;
                search.IsEnabled = true;
                translation = new Lyrics("");
            }
            Rebuild();
            Refresh();
            if (!translated) await TranslateAsync("auto");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notice.Text = "Не удалось открыть выбранный файл.";
        }
    }

    private void ToggleFullscreen()
    {
        if (fullscreen)
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            Left = previousBounds.Left;
            Top = previousBounds.Top;
            Width = previousBounds.Width;
            Height = previousBounds.Height;
            WindowState = previousState;
        }
        else
        {
            var handle = new WindowInteropHelper(this).Handle;
            var monitor = MonitorFromWindow(handle, 2);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info)) return;
            previousState = WindowState;
            previousBounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, ActualWidth, ActualHeight)
                : RestoreBounds;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            var bounds = info.Monitor;
            SetWindowPos(handle, IntPtr.Zero, bounds.Left, bounds.Top, bounds.Right - bounds.Left,
                bounds.Bottom - bounds.Top, 0x0040);
        }

        fullscreen = !fullscreen;
        fullscreenButton.Content = fullscreen ? "Оконный режим" : "На весь экран";
        fullscreenButton.ToolTip = fullscreen ? "Оконный режим (F11 или Esc)" : "На весь экран (F11)";
    }

    private void HighlightAt(int index, bool selected)
    {
        var timestamp = lines[index].Seconds;
        for (var row = index; row >= 0 && lines[row].Seconds == timestamp; row--)
            Highlight(lineViews[row], selected);
    }

    private static void Highlight(Border row, bool selected)
    {
        row.Background = selected ? Selected : Brushes.Transparent;
        row.BorderBrush = selected ? Edge : Brushes.Transparent;
        var words = (StackPanel)row.Child;
        ((TextBlock)words.Children[0]).Foreground = selected ? Ink : Muted;
        if (words.Children.Count > 1)
            ((TextBlock)words.Children[1]).Foreground = selected ? Accent : Muted;
    }

    private static Button MakeButton(string label, RoutedEventHandler click)
    {
        var button = new Button
        {
            Content = label,
            Padding = new Thickness(12, 7, 12, 7),
            Margin = new Thickness(0, 0, 8, 3),
            Foreground = Ink,
            Background = Selected,
            BorderBrush = Edge,
            Cursor = Cursors.Hand
        };
        button.Click += click;
        return button;
    }

    private static string FormatTime(TimeSpan time) =>
        $"{(int)Math.Max(0, time.TotalMinutes)}:{Math.Max(0, time.Seconds):00}";

    private static Brush ColorBrush(uint argb)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        brush.Freeze();
        return brush;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
