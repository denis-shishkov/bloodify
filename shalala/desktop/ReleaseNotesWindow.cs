using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Shalala;

internal sealed partial class ReleaseNotesWindow : Window
{
    static readonly Brush AccentText = new SolidColorBrush(Color.FromRgb(255, 153, 175));

    internal ReleaseNotesWindow(Window owner, string version, Action check)
    {
        InitializeComponent();
        Owner = owner;
        MaxHeight = SystemParameters.WorkArea.Height;
        VersionText.Text = $"Установленная версия {version}";
        CheckButton.Click += (_, _) => check();
        var notes = Notes;
        AddRelease(notes, "1.2.7",
            "В личных плейлистах можно менять обложку и описание.",
            "Сведения о треках доступны для просмотра. Проверка метаданных перенесена на сайт для администраторов.",
            "Плеер и его обновления теперь занимают меньше места.");
        AddRelease(notes, "1.2.6", "В этой версии появилась ручная проверка распознанных записей.");
        AddRelease(notes, "1.2.5",
            "Если AcoustID не находит запись или результат требует проверки, Shalala дополнительно ищет её в Shazam.",
            "При спорном совпадении исходные теги файла сохраняются.");
        AddRelease(notes, "1.2.4",
            "При загрузке в фонотеку Shalala ищет исполнителя и название по звучанию записи.",
            "В информации о треке видны результат поиска и возможные совпадения. При расхождении с тегами исходные данные сохраняются.");
        AddRelease(notes, "1.2.3",
            "Плейлисты, исполнители и альбомы открываются отдельно в боковом меню.",
            "Если тегов нет, плеер разбирает имя файла. Треки без известного исполнителя собраны в разделе «Без исполнителя».",
            "После обновления фонотеки уточнённые названия видны и в сохранённой очереди.");
        AddRelease(notes, "1.2.2",
            "При загрузке обновления видны проценты и сколько мегабайт уже скачано.",
            "Обновили шапку и кнопки окна «Что нового». Полосы прокрутки в плеере теперь тоньше и темнее.");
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

    }

    private void Dismiss(object sender, RoutedEventArgs e) => Close();

    internal void SetStatus(string text, bool checking, int? percent = null)
    {
        Status.Text = text;
        CheckButton.IsEnabled = !checking;
        Percent.Text = percent.HasValue ? $"{percent} %" : "";
        Bar.Visibility = Percent.Visibility = percent.HasValue ? Visibility.Visible : Visibility.Collapsed;
        Bar.Value = percent ?? 0;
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
        bool latest = notes.Children.Count == 0;
        var heading = Text(title, 18, AccentText, FontWeights.SemiBold);
        heading.Margin = new Thickness(0, 0, 0, 8);
        System.Windows.Automation.AutomationProperties.SetHeadingLevel(
            heading, System.Windows.Automation.AutomationHeadingLevel.Level2);
        var rowTitle = new DockPanel();
        if (latest)
        {
            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(109, 29, 55)), CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 3, 10, 3), VerticalAlignment = VerticalAlignment.Top,
                Child = Text("Установлено", 12, Brushes.White, FontWeights.SemiBold)
            };
            DockPanel.SetDock(badge, Dock.Right);
            rowTitle.Children.Add(badge);
        }
        rowTitle.Children.Add(heading);
        group.Children.Add(rowTitle);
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
            Background = new SolidColorBrush(latest ? Color.FromRgb(62, 24, 39) : Color.FromRgb(35, 22, 29)),
            BorderBrush = new SolidColorBrush(latest ? Color.FromRgb(147, 54, 80) : Color.FromRgb(63, 39, 49)),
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
}
