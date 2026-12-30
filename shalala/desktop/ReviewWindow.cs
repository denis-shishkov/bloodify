using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using static Shalala.MainWindow;

namespace Shalala;

internal sealed partial class ReviewWindow : Window
{
    private readonly Dictionary<string, TextBox> inputs = new();
    private readonly Dictionary<string, (Button Button, Dictionary<string,string> Data)> sources = new();
    private readonly Func<bool> playback;
    private readonly Func<string, Dictionary<string,string>, Task> save;
    private string selected = "current";
    private bool saving;
    private bool dirty;
    private const string Hint = "Правки сохранятся в вашем профиле. Файл останется без изменений.";

    internal ReviewWindow(MainWindow owner, Song song, TrackReview review, Func<bool> play, bool playing,
        Func<string, Dictionary<string,string>, Task> submit)
    {
        Resources[typeof(Button)] = owner.FindResource(typeof(Button));
        InitializeComponent();
        Owner = owner;
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        TrackLabel.Text = string.Join(" — ", new[] {song.Artist, song.Title}.Where(x => !string.IsNullOrWhiteSpace(x)));
        playback = play;
        save = submit;
        PlaybackLabel(playing);
        foreach (var (key, caption) in new[] { ("artist","Исполнитель"), ("title","Название"), ("album","Альбом"),
                     ("albumArtist","Исполнитель альбома"), ("year","Год выпуска"), ("genre","Жанр") })
        {
            var field = new StackPanel { Margin = new Thickness(6,9,6,0) };
            field.Children.Add(new TextBlock { Text = caption, FontSize = 13, Margin = new Thickness(0,0,0,5), Foreground = Brush("#e1b8c5") });
            var box = inputs[key] = new TextBox { MinHeight = 38 };
            if (key == "year") box.MaxLength = 4;
            AutomationProperties.SetName(box, caption);
            box.TextChanged += (_, _) => { dirty = true; Message.Text = Hint; };
            field.Children.Add(box);
            Fields.Children.Add(field);
        }
        AddChoice("current", "Сейчас", review.Current);
        AddChoice("acoustid", "AcoustID" + (review.Acoustid != null && int.TryParse(review.Score, out var score) ? $" · {score}%" : ""), review.Acoustid);
        AddChoice("shazam", "Shazam", review.Shazam);
        SelectChoice("current");
        Closing += (_, e) => e.Cancel = saving;
    }

    private void AddChoice(string id, string label, Dictionary<string,string>? data)
    {
        var stack = new StackPanel();
        void Line(string? text, double size, string color, bool bold = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            stack.Children.Add(new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Foreground = Brush(color),
                Margin = new Thickness(0,0,0,4) });
        }
        Line(label, 13, "#ffadc2", true);
        if (data == null) Line("Нет совпадения", 14, "#d4b8c0");
        else
        {
            Line(data.GetValueOrDefault("title"), 16, "#fff5f7", true);
            Line(data.GetValueOrDefault("artist"), 14, "#ffedf2");
            Line(string.Join(" · ", new[] {"album","year","genre"}.Select(k => data.GetValueOrDefault(k))
                .Where(x => !string.IsNullOrWhiteSpace(x))), 12, "#dcbeca");
            if (data.GetValueOrDefault("albumArtist") != data.GetValueOrDefault("artist"))
                if (!string.IsNullOrWhiteSpace(data.GetValueOrDefault("albumArtist")))
                    Line("Исполнитель альбома · " + data["albumArtist"], 12, "#dcbeca");
        }
        var card = new Button { Style = (Style)FindResource("SourceCard"), Content = stack, Padding = new Thickness(13,12,13,9), MinHeight = 130,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, IsEnabled = data != null,
            Background = Brush("#2c1d24"), Margin = new Thickness(5,0,5,0) };
        AutomationProperties.SetName(card, label);
        if (data != null)
        {
            sources[id] = (card, data);
            card.Click += (_, _) => SelectChoice(id);
        }
        Choices.Children.Add(card);
    }

    private void SelectChoice(string id)
    {
        if (dirty && MessageBox.Show(this, "Заменить несохранённые правки выбранным вариантом?", "Проверка трека",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        selected = id;
        foreach (var (key, option) in sources)
        {
            option.Button.Background = Brush(key == selected ? "#84213f" : "#332129");
            var caption = (TextBlock)((StackPanel)option.Button.Content).Children[0];
            caption.Text = (key == selected ? "✓  " : "") + AutomationProperties.GetName(option.Button);
        }
        foreach (var (key, box) in inputs)
        {
            var value = sources[id].Data.GetValueOrDefault(key);
            box.Text = string.IsNullOrWhiteSpace(value) ? sources["current"].Data.GetValueOrDefault(key) ?? "" : value;
            box.CaretIndex = 0;
        }
        dirty = false;
        Message.Text = id == "current" ? Hint : "Пустые поля варианта дополнены данными из фонотеки. Проверьте их перед сохранением.";
    }

    private void PlaybackLabel(bool playing) => Listen.Content = playing ? "Ⅱ  Пауза" : "▶  Слушать";
    private void TogglePlay(object sender, RoutedEventArgs e) => PlaybackLabel(playback());
    private void Reset(object sender, RoutedEventArgs e) => SelectChoice("current");
    private void Dismiss(object sender, RoutedEventArgs e) { if (!saving) Close(); }

    private async void Submit(object sender, RoutedEventArgs e)
    {
        if (saving) return;
        var fields = inputs.ToDictionary(k => k.Key, k => k.Value.Text.Trim());
        if (fields["title"].Length == 0) { Message.Text = "Укажите название трека."; inputs["title"].Focus(); return; }
        if (fields["year"] is { Length: > 0 } year && !System.Text.RegularExpressions.Regex.IsMatch(year, "^[1-9][0-9]{3}$"))
        { Message.Text = "Укажите год четырьмя цифрами или оставьте поле пустым."; inputs["year"].Focus(); return; }
        saving = true;
        IsEnabled = false;
        Message.Text = "Сохраняю…";
        try
        {
            await save(dirty ? "manual" : selected, fields);
            saving = false;
            DialogResult = true;
        }
        catch (ProfileException error) { Message.Text = error.Message; }
        catch (SessionExpiredException) { Message.Text = "Сеанс завершён. Войдите в Shalala снова."; }
        catch (Exception) { Message.Text = "Не удалось подтвердить сохранение. Проверьте соединение и обновите список."; }
        finally { saving = false; IsEnabled = true; }
    }
}
