using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Shalala;

internal sealed class ReleaseNotesWindow : Window
{
    static readonly Brush MutedText = new SolidColorBrush(Color.FromRgb(217, 192, 201));
    static readonly Brush AccentText = new SolidColorBrush(Color.FromRgb(255, 153, 175));
    readonly TextBlock status = Text("", 13, MutedText);
    readonly Button checkButton = Button("Проверить обновления", Color.FromRgb(174, 28, 63));

    internal ReleaseNotesWindow(Window owner, string version, Action check)
    {
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Title = "Shalala · Что нового";
        Width = 580;
        Height = 620;
        MinWidth = 390;
        MinHeight = 360;
        MaxHeight = SystemParameters.WorkArea.Height;
        ShowInTaskbar = false;
        Background = new LinearGradientBrush(Color.FromRgb(73, 14, 26), Color.FromRgb(17, 12, 16), 90);
        Foreground = Brushes.White;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14;
        UseLayoutRounding = true;

        var layout = new DockPanel();
        Content = layout;

        var top = new DockPanel { Margin = new Thickness(30, 24, 30, 18) };
        top.Children.Add(new Image
        {
            Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Shalala.png")),
            Width = 48, Height = 48, Margin = new Thickness(0, 3, 14, 0)
        });
        var header = new StackPanel();
        top.Children.Add(header);
        var heading = Text("Что нового", 30, Brushes.White, FontWeights.SemiBold);
        System.Windows.Automation.AutomationProperties.SetHeadingLevel(
            heading, System.Windows.Automation.AutomationHeadingLevel.Level1);
        header.Children.Add(heading);
        header.Children.Add(Text($"Установленная версия {version}", 13, AccentText));
        DockPanel.SetDock(top, Dock.Top);
        layout.Children.Add(top);

        var footer = new StackPanel { Margin = new Thickness(30, 14, 30, 20) };
        status.Margin = new Thickness(0, 0, 0, 10);
        status.Visibility = Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetLiveSetting(
            status, System.Windows.Automation.AutomationLiveSetting.Polite);
        footer.Children.Add(status);

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        checkButton.Margin = new Thickness(0, 0, 8, 0);
        checkButton.Click += (_, _) => check();
        buttons.Children.Add(checkButton);
        var close = Button("Закрыть", Color.FromRgb(59, 38, 48));
        close.Click += (_, _) => Close();
        buttons.Children.Add(close);
        footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);

        var notes = new StackPanel { Margin = new Thickness(30, 0, 30, 0) };
        AddRelease(notes, "1.2.1",
            "У Shalala появился свой логотип в плеере и на панели задач Windows.",
            "Раздел слева теперь называется «Альбомы, артисты и папки». Так понятнее, почему рядом с альбомами видны имена исполнителей.");
        AddRelease(notes, "1.2.0",
            "Плеер загружает обновление в фоне и устанавливает его при закрытии.",
            "Если новая версия не запускается, плеер возвращается к предыдущей.",
            "Историю выпусков можно открыть в окне «Что нового».");
        AddRelease(notes, "1.1.1",
            "Плеер запоминает текущую песню, очередь и позицию воспроизведения отдельно для каждого профиля.");
        AddRelease(notes, "1.1.0",
            "Караоке ищет синхронизированные тексты песен в LRCLIB.",
            "Офлайн-переводчик переводит тексты с английского и испанского на русский.",
            "Плеер проверяет цифровую подпись при поиске обновлений.");
        AddRelease(notes, "Ранние выпуски",
            "Каталог Shalala, поиск по каталогу и воспроизведение файлов с компьютера.",
            "Профили, личная фонотека, избранное и плейлисты.",
            "Караоке с локальными текстами и визуализатор звука.");

        layout.Children.Add(new ScrollViewer
        {
            Content = notes,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
    }

    internal void SetStatus(string text, bool checking)
    {
        status.Text = text;
        status.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        checkButton.IsEnabled = !checking;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    static void AddRelease(Panel notes, string title, params string[] changes)
    {
        var group = new StackPanel();
        var heading = Text(title, 18, AccentText, FontWeights.SemiBold);
        heading.Margin = new Thickness(0, 0, 0, 8);
        System.Windows.Automation.AutomationProperties.SetHeadingLevel(
            heading, System.Windows.Automation.AutomationHeadingLevel.Level2);
        group.Children.Add(heading);
        foreach (var change in changes)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var bullet = Text("•", 14, AccentText);
            bullet.Margin = new Thickness(0, 0, 10, 0);
            row.Children.Add(bullet);
            row.Children.Add(Text(change, 14, Brushes.White));
            group.Children.Add(row);
        }

        notes.Children.Add(new Border
        {
            Child = group,
            Background = new SolidColorBrush(Color.FromRgb(42, 24, 33)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(93, 52, 67)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 12, 16, 8),
            Margin = new Thickness(0, 0, 0, 10)
        });
    }

    static TextBlock Text(string text, double size, Brush color, FontWeight? weight = null) =>
        new()
        {
            Text = text,
            FontSize = size,
            Foreground = color,
            FontWeight = weight ?? FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap
        };

    static Button Button(string text, Color background) =>
        new()
        {
            Content = text,
            Background = new SolidColorBrush(background),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(15, 8, 15, 8),
            MinHeight = 36
        };
}
