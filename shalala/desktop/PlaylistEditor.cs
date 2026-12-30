using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace Shalala;

internal sealed class PlaylistEditor : Window
{
    const int DescriptionLimit = 500;
    readonly TextBox name = new() { MaxLength = 100 };
    readonly TextBox description = new()
    {
        MaxLength = DescriptionLimit, AcceptsReturn = true, Height = 104,
        TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    readonly Border preview = new() { Width = 96, Height = 96, CornerRadius = new CornerRadius(8) };
    readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, Foreground = MainWindow.Brush("#ff9fb2") };
    readonly Button remove;
    readonly Button save;
    readonly StackPanel form = new() { Margin = new Thickness(24) };
    readonly Playlist? playlist;
    readonly Func<object, Action<string>?, Task<bool>> submit;
    string cover;
    bool pending;

    internal string PlaylistName => name.Text.Trim();

    internal PlaylistEditor(MainWindow owner, Playlist? playlist, Func<object, Action<string>?, Task<bool>> submit)
    {
        this.playlist = playlist;
        this.submit = submit;
        cover = playlist?.Cover ?? "";
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Title = playlist == null ? "Новый плейлист" : "Редактирование плейлиста";
        Width = 478;
        MaxHeight = SystemParameters.WorkArea.Height - 20;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        Background = MainWindow.Brush("#20151b");
        Foreground = Brushes.White;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14;
        Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        form.Children.Add(new TextBlock
        {
            Text = Title, FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 18)
        });

        var artwork = new DockPanel { LastChildFill = true };
        preview.Margin = new Thickness(0, 0, 16, 0);
        artwork.Children.Add(preview);
        var coverActions = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        coverActions.Children.Add(new TextBlock { Text = "Обложка", FontWeight = FontWeights.SemiBold });
        var coverButtons = new WrapPanel { Margin = new Thickness(0, 6, 0, 4) };
        var choose = MakeButton("Выбрать файл…");
        choose.Click += PickCover;
        remove = MakeButton("Убрать");
        remove.Click += (_, _) => { cover = ""; UpdateCover(); };
        coverButtons.Children.Add(choose);
        coverButtons.Children.Add(remove);
        coverActions.Children.Add(coverButtons);
        coverActions.Children.Add(new TextBlock { Text = "Для обложки используется центр изображения.", Foreground = MainWindow.Brush("#c4a6b0"), TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        artwork.Children.Add(coverActions);
        form.Children.Add(artwork);
        UpdateCover();

        name.Text = playlist?.Name ?? "";
        AddField("Название", name);
        description.Text = playlist?.Description ?? "";
        AddField("Описание", description);
        var count = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, Foreground = MainWindow.Brush("#c4a6b0"), FontSize = 12, Margin = new Thickness(0, 4, 0, 0) };
        void SetCount() => count.Text = $"{description.Text.Length} / {DescriptionLimit}";
        description.TextChanged += (_, _) => SetCount();
        SetCount();
        form.Children.Add(count);

        message.Margin = new Thickness(0, 8, 0, 0);
        message.Visibility = Visibility.Collapsed;
        form.Children.Add(message);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        actions.Children.Add(MakeButton("Отмена", isCancel: true));
        save = MakeButton(playlist == null ? "Создать" : "Сохранить", primary: true);
        save.IsDefault = true;
        save.IsEnabled = PlaylistName.Length > 0;
        save.Click += Save;
        actions.Children.Add(save);
        form.Children.Add(actions);
        name.TextChanged += (_, _) => save.IsEnabled = PlaylistName.Length > 0;
        Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        Closing += (_, e) => e.Cancel = pending;
    }

    void AddField(string title, TextBox field)
    {
        form.Children.Add(new Label
        {
            Content = title, Target = field, Foreground = Brushes.White,
            Padding = new Thickness(0), Margin = new Thickness(0, 14, 0, 6)
        });
        AutomationProperties.SetName(field, title);
        field.Background = MainWindow.Brush("#2d2027");
        field.Foreground = Brushes.White;
        field.CaretBrush = Brushes.White;
        field.BorderBrush = MainWindow.Brush("#6c4a57");
        field.Padding = new Thickness(10, 7, 10, 7);
        form.Children.Add(field);
    }

    Button MakeButton(string title, bool primary = false, bool isCancel = false) => new()
    {
        Style = Owner.TryFindResource(typeof(Button)) as Style, Content = title, IsCancel = isCancel,
        Margin = new Thickness(0, 0, 6, 0), Background = MainWindow.Brush(primary ? "#c41941" : "#462d38")
    };

    void UpdateCover()
    {
        PlaylistCover.Set(preview, cover);
        remove.IsEnabled = cover.Length > 0;
    }

    void ShowError(string text)
    {
        message.Text = text;
        message.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void PickCover(object sender, RoutedEventArgs e)
    {
        var chooser = new OpenFileDialog
        {
            Title = "Выбрать обложку плейлиста",
            Filter = "Изображения|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.gif;*.tif;*.tiff|Все файлы|*.*"
        };
        if (chooser.ShowDialog(this) != true) return;
        try
        {
            cover = PlaylistCover.Encode(chooser.FileName);
            UpdateCover();
            ShowError("");
        }
        catch (InvalidDataException ex) { ShowError(ex.Message); }
        catch (Exception ex) when (ex is IOException or FormatException or NotSupportedException or ArgumentException or UnauthorizedAccessException or COMException)
        {
            ShowError("Не удалось открыть изображение. Выберите другой файл.");
        }
    }

    async void Save(object sender, RoutedEventArgs e)
    {
        var command = new Dictionary<string, object> { ["op"] = playlist == null ? "create" : "edit" };
        if (playlist != null) command["id"] = playlist.Id;
        if (PlaylistName != playlist?.Name) command["name"] = PlaylistName;
        var summary = description.Text.ReplaceLineEndings("\n").Trim();
        if (summary != (playlist?.Description ?? "")) command["description"] = summary;
        if (cover != (playlist?.Cover ?? "")) command["cover"] = cover;

        ShowError("");
        pending = true;
        form.IsEnabled = false;
        bool saved;
        try { saved = await submit(command, ShowError); }
        finally { pending = false; form.IsEnabled = true; }
        if (saved) DialogResult = true;
    }
}

public partial class MainWindow
{
    private FrameworkElement PlaylistSummary(Playlist playlist, bool compact)
    {
        double size = compact ? 44 : 84;
        var row = new DockPanel { LastChildFill = true };
        var cover = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(7),
            Margin = new Thickness(0, 0, compact ? 11 : 15, 0), VerticalAlignment = VerticalAlignment.Top
        };
        PlaylistCover.Set(cover, playlist.Cover);
        row.Children.Add(cover);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (compact)
        {
            text.Children.Add(new TextBlock
            {
                Text = playlist.Name, FontSize = 15, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        text.Children.Add(new TextBlock { Text = "Треков: " + playlist.Items.Length, Foreground = Brush("#c4a6b0"), FontSize = 12 });
        if (!string.IsNullOrWhiteSpace(playlist.Description))
        {
            text.Children.Add(new TextBlock
            {
                Text = compact ? string.Join(" ", playlist.Description.Split('\n', StringSplitOptions.RemoveEmptyEntries)) : playlist.Description,
                TextWrapping = compact ? TextWrapping.NoWrap : TextWrapping.Wrap,
                TextTrimming = compact ? TextTrimming.CharacterEllipsis : TextTrimming.None,
                Foreground = Brush("#e8ced5"), Margin = new Thickness(0, 3, 0, 0)
            });
        }
        row.Children.Add(text);
        return row;
    }
}
