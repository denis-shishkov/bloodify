using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Shalala;

public sealed record Song(string Title, string Artist, string Path)
{
    public string? Album { get; init; }
    public string? AlbumArtist { get; init; }
    public string? Year { get; init; }
}

public partial class MainWindow : Window
{
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".m4a", ".aac", ".wma", ".flac", ".mp4"
    };

    private static readonly string StatePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shalala", "library.json");

    private readonly List<Song> library = [];
    private readonly List<Song> queue = [];
    private readonly Stack<int> history = new();
    private readonly HashSet<string> favorites = new(StringComparer.OrdinalIgnoreCase);
    private readonly AudioEngine player = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private Page page = Page.Home;
    private List<Song> collection = [];
    private string collectionTitle = "";
    private int currentIndex = -1;
    private bool playing;
    private bool shuffle;
    private bool repeat;
    private bool updatingPosition;
    private bool changingSearch;
    private double lastVolume = .75;
    private Song? Current => currentIndex >= 0 && currentIndex < queue.Count ? queue[currentIndex] : null;

    private enum Page { Lists, Artists, Albums, Catalog, Picks, Home, Library, Favorites, Queue, Collection, Review }
    private sealed record SavedLibrary(List<Song> Songs, List<string> Favorites);

    public MainWindow()
    {
        InitializeComponent();
        player.Volume = Volume.Value;
        player.MediaOpened += (_, _) => UpdatePosition();
        player.MediaEnded += (_, _) => Advance(false);
        player.MediaFailed += (_, _) =>
        {
            player.Close();
            playing = false;
            SetStatus($"Не удалось открыть «{Current?.Title}».");
            UpdatePlayback();
        };
        timer.Tick += (_, _) => UpdatePosition();
        StateChanged += (_, _) =>
        {
            MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
            var area = SystemParameters.WorkArea;
            MaxHeight = WindowState == WindowState.Maximized ? area.Height + SystemParameters.WindowResizeBorderThickness.Top * 2 : double.PositiveInfinity;
        };
        Closed += (_, _) =>
        {
            SavePlayback();
            browsing?.Cancel();
            coverRequest?.Cancel();
            spectrum?.Close();
            timer.Stop();
            player.Close();
            FinishUpdates();
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        RestoreLibrary();
        Render();
        UpdatePlayback();
        timer.Start();
        StartUpdates();
        var paths = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var restore = paths.Length == 0 || paths is ["--preview"] or ["--catalog"];
        if (paths is ["--catalog"]) Navigate(Page.Catalog);
        if (CloudLibrary.Remembered) await RestoreProfile(restore);
        else if (restore) RestorePlayback();
        if (paths is ["--preview"] && !CloudLibrary.Connected) OnConnect(this, new RoutedEventArgs());
        else if (paths is ["--preview"]) Navigate(Page.Library);
        else if (paths.Length > 0 && paths is not ["--catalog"]) await AddPathsAsync(paths);
    }

    private void RestoreLibrary()
    {
        try
        {
            if (!File.Exists(StatePath)) return;
            var saved = JsonSerializer.Deserialize<SavedLibrary>(File.ReadAllText(StatePath));
            if (saved is null) return;
            library.AddRange(saved.Songs.Where(song => File.Exists(song.Path)).Select(LocalTags.RefreshSaved));
            favorites.UnionWith(saved.Favorites.Where(path => !IsStream(path)));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException)
        {
            SetStatus("Не удалось прочитать сохранённую фонотеку.");
        }
    }

    private void SaveLibrary()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            var saved = new SavedLibrary(library.Where(song => !IsStream(song.Path)).ToList(), favorites.ToList());
            var temporary = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(saved));
                File.Move(temporary, StatePath, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            SetStatus("Не удалось сохранить фонотеку.");
        }
    }

    private async void OnOpenFiles(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Открыть музыку",
            Multiselect = true,
            Filter = "Аудиофайлы|*.mp3;*.wav;*.m4a;*.aac;*.wma;*.flac;*.mp4|Все файлы|*.*"
        };
        if (dialog.ShowDialog(this) == true) await AddPathsAsync(dialog.FileNames);
    }

    private async void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Открыть папку с музыкой" };
        if (dialog.ShowDialog(this) == true) await AddPathsAsync([dialog.FolderName]);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) await AddPathsAsync(paths);
    }

    private async Task AddPathsAsync(string[] paths)
    {
        SetStatus("Поиск аудиофайлов…");
        List<Song> found;
        try
        {
            found = await Task.Run(() => FindSongs(paths));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus("Не удалось прочитать выбранные файлы.");
            return;
        }
        if (found.Count == 0)
        {
            SetStatus("Аудиофайлы не найдены.");
            return;
        }
        AddToLibrary(found);
        SetStatus("");
        SaveLibrary();
        Navigate(Page.Library);
        PlaySet(found, 0);
    }

    private static List<Song> FindSongs(IEnumerable<string> paths)
    {
        var songs = new List<Song>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };
        foreach (var item in paths)
        {
            IEnumerable<string> files = Directory.Exists(item)
                ? Directory.EnumerateFiles(item, "*", options).Order(StringComparer.CurrentCultureIgnoreCase)
                : [item];
            foreach (var filename in files)
            {
                if (!AudioExtensions.Contains(Path.GetExtension(filename)) || !File.Exists(filename)) continue;
                var path = Path.GetFullPath(filename);
                if (!visited.Add(path)) continue;
                var name = Path.GetFileNameWithoutExtension(path);
                songs.Add(LocalTags.Describe(path, name, LocalTags.Read(path, false)));
            }
        }
        return songs;
    }

    private void AddToLibrary(IEnumerable<Song> songs)
    {
        var known = library.Select(song => song.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        library.AddRange(songs.Where(song => known.Add(song.Path)));
    }

    private static bool IsStream(string path) =>
        Uri.TryCreate(path, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https");

    private void OnNavigate(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<Page>(tag, out var target)) Navigate(target);
    }

    private void Navigate(Page next)
    {
        if (next == Page.Review) showVerified = false;
        selectedList = null;
        route = next switch { Page.Catalog => new("home", "Каталог Shalala"), Page.Picks => new("mix", "Для вас"), _ => null };
        back.Clear();
        page = next;
        changingSearch = true;
        Search.Clear();
        SearchPlaceholder.Visibility = Visibility.Visible;
        changingSearch = false;
        Render();
        MainScroll.ScrollToTop();
    }

    private void OnSearch(object sender, TextChangedEventArgs e)
    {
        if (SearchPlaceholder is null || changingSearch) return;
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(Search.Text) ? Visibility.Visible : Visibility.Collapsed;
        Render();
        MainScroll.ScrollToTop();
    }

    private void Render()
    {
        browsing?.Cancel();
        browsing?.Dispose();
        browsing = new CancellationTokenSource();
        CatalogRows.Children.Clear();
        var search = Search.Text.Trim();
        var navigationPage = page == Page.Collection ? collectionSource : page;
        UpdateReviewBadge();
        ReviewNav.Background = navigationPage == Page.Review && search.Length == 0 ? Brush("#241b20") : Brushes.Transparent;
        foreach (var (button, target) in new[] { (HomeNav, Page.Home), (CatalogNav, Page.Catalog), (PicksNav, Page.Picks), (LibraryNav, Page.Library), (FavoritesNav, Page.Favorites), (QueueNav, Page.Queue), (ListsNav, Page.Lists), (ArtistsNav, Page.Artists), (AlbumsNav, Page.Albums) })
            button.Background = navigationPage == target && search.Length == 0 ? Brush("#241b20") : Brushes.Transparent;
        Shortcuts.Children.Clear();
        AlbumCards.Children.Clear();
        TrackRows.Children.Clear();

        PageTitle.Text = search.Length > 0 ? "Поиск" : page switch
        {
            Page.Favorites => "Избранное",
            Page.Library => "Моя фонотека",
            Page.Review => "Требуют проверки",
            Page.Queue => "Очередь",
            Page.Artists => "Исполнители",
            Page.Albums => "Альбомы",
            Page.Collection => collectionTitle,
            _ => "Ваша музыка"
        };
        SectionTitle.Visibility = Visibility.Collapsed;
        Shortcuts.Visibility = Visibility.Collapsed;
        if (search.Length > 0)
        {
            var results = library.Where(song => (song.Title + " " + ArtistName(song) + " " + song.Album + " " +
                (IsStream(song.Path) ? "" : Path.GetFileName(Path.GetDirectoryName(song.Path))))
                .Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToList();
            if (results.Count > 0)
            {
                TrackRows.Children.Add(Heading("Ваша фонотека"));
                RenderTracks(results, "");
            }
            _ = BrowseAsync(new("search", search), browsing.Token);
            return;
        }

        switch (page)
        {
            case Page.Review:
                RenderReviews();
                break;
            case Page.Lists:
                RenderLists(browsing.Token);
                break;
            case Page.Artists:
                RenderLibraryGroups(ArtistGroups(), "В фонотеке пока нет треков.");
                break;
            case Page.Albums:
                RenderLibraryGroups(AlbumGroups(), "В фонотеке пока нет треков с названием альбома.");
                break;
            case Page.Catalog:
            case Page.Picks:
                if (route != null) { PageTitle.Text = route.Title; _ = BrowseAsync(route, browsing.Token); }
                break;
            case Page.Home:
                RenderHome(AlbumGroups());
                break;
            case Page.Library:
                RenderTracks(library.ToList(), "Откройте аудиофайлы или подключите Shalala.");
                break;
            case Page.Favorites:
                RenderTracks(library.Where(IsLiked).ToList(), CloudLibrary.Connected ? "" : "Местное избранное пока пусто.");
                if (CloudLibrary.Connected) _ = BrowseAsync(new("favorites", "Избранное профиля"), browsing.Token);
                break;
            case Page.Queue:
                RenderTracks(queue.ToList(), "Включите трек, чтобы создать очередь.");
                break;
            case Page.Collection:
                var previous = Chip("‹  " + (collectionSource == Page.Artists ? "Все исполнители" : "Все альбомы"),
                    () => Navigate(collectionSource));
                previous.HorizontalAlignment = HorizontalAlignment.Left;
                TrackRows.Children.Add(previous);
                RenderTracks(collection, "В подборке нет треков.");
                break;
        }
    }

    private void RenderHome(IEnumerable<LibraryGroup> albums)
    {
        Shortcuts.Visibility = Visibility.Visible;
        AddShortcut("Избранное", "\uEB51", 0, (_, _) => Navigate(Page.Favorites));
        AddShortcut("Моя фонотека", "\uE8F1", 1, (_, _) => Navigate(Page.Library));
        AddShortcut("Каталог Shalala", "\uE8F1", 2, (_, _) => Navigate(Page.Catalog));
        AddShortcut("Рекомендации", "\uE945", 3, (_, _) => Navigate(Page.Picks));
        AddShortcut("Визуализатор", "\uE9D9", 4, OnSpectrum);
        AddShortcut("Очередь", "\uE90B", 5, (_, _) => Navigate(Page.Queue));

        if (library.Count == 0)
        {
            var drop = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = Brush("#45182028"),
                BorderThickness = new Thickness(1),
                BorderBrush = Brush("#54313b"),
                Height = 180,
                Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center }
            };
            var content = (StackPanel)drop.Child;
            content.Children.Add(new TextBlock
            {
                Text = "\uE8E5",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 23,
                Foreground = Brush("#ff758f"),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = "Перетащите сюда файлы или папку",
                FontSize = 19,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 12, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            TrackRows.Children.Add(drop);
            return;
        }

        RenderAlbumCards(albums);
    }

    private void RenderAlbumCards(IEnumerable<LibraryGroup> albums)
    {
        foreach (var (album, index) in albums.Select((item, index) => (item, index)))
        {
            var artwork = new ArtTile(index) { Height = 170, SnapsToDevicePixels = true };
            var cover = new Border { CornerRadius = new CornerRadius(8), Height = 170, Child = artwork };
            if (index < 12 && browsing != null)
                _ = LoadCollectionCover(cover, album.Songs[0], browsing.Token);
            var panel = new StackPanel();
            panel.Children.Add(cover);
            panel.Children.Add(new TextBlock
            {
                Text = album.Name,
                FontWeight = FontWeights.SemiBold,
                FontSize = 15,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 9, 0, 3)
            });
            panel.Children.Add(Label(album.Artist!, 12, (Brush)FindResource("Muted")));
            var button = new Button
            {
                Content = panel,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(7, 0, 7, 19),
                ToolTip = album.Title
            };
            button.Click += (_, _) => OpenCollection(album, Page.Albums);
            AlbumCards.Children.Add(button);
        }
        if (AlbumCards.Children.Count == 0) return;
        SectionTitle.Visibility = Visibility.Visible;
        SectionTitle.Text = "Альбомы";
    }

    private void AddShortcut(string title, string glyph, int art, RoutedEventHandler click)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var tile = new Border
        {
            Background = ArtTile.Gradient(art),
            CornerRadius = new CornerRadius(7, 0, 0, 7),
            Child = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 21,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            }
        };
        grid.Children.Add(tile);
        var text = Label(title, 14);
        text.Margin = new Thickness(11, 0, 5, 0);
        text.FontWeight = FontWeights.SemiBold;
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var button = new Button
        {
            Content = grid,
            Background = Brush("#4affafba"),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = 56,
            Margin = new Thickness(5, 0, 5, 10)
        };
        button.Click += click;
        Shortcuts.Children.Add(button);
    }

    private void RenderTracks(List<Song> songs, string empty)
    {
        if (songs.Count == 0)
        {
            if (empty.Length > 0) TrackRows.Children.Add(Label(empty, 15, (Brush)FindResource("Muted")));
            return;
        }

        for (var index = 0; index < songs.Count; index++)
        {
            var selectedIndex = index;
            var song = songs[index];
            var active = song.Path == Current?.Path;
            var row = new Grid { Margin = new Thickness(0, 0, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
            var details = InfoButton(song);
            Grid.SetColumn(details, 3); row.Children.Add(details);
            var plus = IsStream(song.Path) ? AddButton(SongKey(song)) : UploadButton(song);
            Grid.SetColumn(plus, 2); row.Children.Add(plus);
            var play = new Button
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 0, 10, 0),
                Height = 48,
                Background = active ? Brush("#53252f") : Brush("#18ffb7c9"),
                ToolTip = "Воспроизвести " + song.Title
            };
            var inner = new Grid();
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var muted = (Brush)FindResource("Muted");
            inner.Children.Add(Label(active ? "▶" : (index + 1).ToString(), 12, active ? (Brush)FindResource("Accent") : muted));
            var title = Label(song.Title, 14);
            Grid.SetColumn(title, 1);
            inner.Children.Add(title);
            var artist = Label(string.Join(" · ", new[] { DisplayArtist(ArtistName(song)), song.Album, song.Year }.Where(s => !string.IsNullOrWhiteSpace(s))), 12, muted);
            artist.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(artist, 2);
            inner.Children.Add(artist);
            play.Content = inner;
            play.Click += (_, _) => PlaySet(songs, selectedIndex);
            row.Children.Add(play);
            var favorite = new Button
            {
                Style = (Style)FindResource("Icon"),
                Content = IsLiked(song) ? "\uEB52" : "\uEB51",
                ToolTip = IsStream(song.Path) ? "Избранное профиля" : "Избранное на этом компьютере"
            };
            favorite.Click += (_, _) => ToggleFavorite(song);
            Grid.SetColumn(favorite, 1);
            row.Children.Add(favorite);
            TrackRows.Children.Add(row);
        }
    }

    private static TextBlock Label(string text, double size, Brush? foreground = null)
    {
        var label = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        if (foreground is not null) label.Foreground = foreground;
        return label;
    }

    internal static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));

    private void PlaySet(List<Song> songs, int index)
    {
        if (!songs.SequenceEqual(queue))
        {
            queue.Clear();
            queue.AddRange(songs);
            history.Clear();
        }
        else if (currentIndex >= 0 && currentIndex != index) history.Push(currentIndex);
        StartTrack(index);
    }

    private void StartTrack(int index, bool resume = false)
    {
        currentIndex = index;
        var song = queue[index];
        player.Open(new Uri(song.Path, UriKind.Absolute), resume);
        player.Play();
        playing = true;
        SetStatus("");
        UpdatePlayback();
        // Keep the search filters, loaded catalog page and scroll position during playback.
        if (Search.Text.Trim().Length == 0 && page is Page.Library or Page.Queue or Page.Collection or Page.Favorites)
            Render();
    }

    private void Advance(bool manual)
    {
        if (queue.Count == 0) return;
        int target;
        if (shuffle && queue.Count > 1)
        {
            target = Random.Shared.Next(queue.Count - 1);
            if (target >= currentIndex) target++;
        }
        else if (currentIndex + 1 < queue.Count) target = currentIndex + 1;
        else if (repeat) target = 0;
        else
        {
            if (!manual)
            {
                player.Stop();
                playing = false;
                UpdatePlayback();
            }
            return;
        }
        history.Push(currentIndex);
        StartTrack(target);
    }

    private void OnPlay(object sender, RoutedEventArgs e)
    {
        if (Current is null)
        {
            if (library.Count == 0) OnOpenFiles(sender, e);
            else PlaySet(library.ToList(), 0);
            return;
        }
        if (player.Source is null)
        {
            StartTrack(currentIndex, resume: true);
            return;
        }
        if (playing) player.Pause();
        else player.Play();
        playing = !playing;
        UpdatePlayback();
    }

    private void OnPrevious(object sender, RoutedEventArgs e)
    {
        if (Current is null) return;
        if (player.Position.TotalSeconds > 3 && player.NaturalDuration.HasTimeSpan)
        {
            player.Position = TimeSpan.Zero;
            UpdatePosition();
        }
        else if (history.TryPop(out var previous)) StartTrack(previous);
        else if (currentIndex > 0) StartTrack(currentIndex - 1);
    }

    private void OnNext(object sender, RoutedEventArgs e) => Advance(true);

    private void OnShuffle(object sender, RoutedEventArgs e)
    {
        shuffle = !shuffle;
        ShuffleButton.Foreground = Brush(shuffle ? "#ff4266" : "#fff4f5");
        ShuffleButton.ToolTip = shuffle ? "Перемешивание включено" : "Перемешать";
    }

    private void OnRepeat(object sender, RoutedEventArgs e)
    {
        repeat = !repeat;
        RepeatButton.Foreground = Brush(repeat ? "#ff4266" : "#fff4f5");
        RepeatButton.ToolTip = repeat ? "Повтор очереди включён" : "Повтор очереди";
    }

    private void ToggleFavorite(Song song)
    {
        if (song.Path.StartsWith("https://preview.shalala.ru/api/v1/audio/", StringComparison.Ordinal)
            && long.TryParse(song.Path.Split('/')[^1], out var id))
        {
            ToggleProfileFavorite("track", id);
            return;
        }
        if (IsStream(song.Path))
        {
            if (SongKey(song).Audio is Guid audio) _ = EditList(new { op = "like", audio, liked = !IsLiked(song) });
            return;
        }
        if (!favorites.Add(song.Path)) favorites.Remove(song.Path);
        SaveLibrary();
        UpdatePlayback();
        Render();
    }

    private void OnFavorite(object sender, RoutedEventArgs e)
    {
        if (Current is { } song) ToggleFavorite(song);
    }

    private void OnVolume(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        player.Volume = e.NewValue;
        if (MuteButton is not null) MuteButton.Content = e.NewValue == 0 ? "\uE74F" : "\uE767";
    }

    private void OnMute(object sender, RoutedEventArgs e)
    {
        if (Volume.Value > 0)
        {
            lastVolume = Volume.Value;
            Volume.Value = 0;
        }
        else Volume.Value = lastVolume;
    }

    private void OnPosition(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!updatingPosition && player.NaturalDuration.HasTimeSpan)
            player.Position = TimeSpan.FromSeconds(e.NewValue);
    }

    private void UpdatePosition()
    {
        var duration = player.NaturalDuration.HasTimeSpan ? player.NaturalDuration.TimeSpan : TimeSpan.Zero;
        var position = duration > TimeSpan.Zero ? player.Position : TimeSpan.Zero;
        updatingPosition = true;
        Position.IsEnabled = duration > TimeSpan.Zero;
        Position.Maximum = Math.Max(1, duration.TotalSeconds);
        Position.Value = position.TotalSeconds;
        updatingPosition = false;
        TimeText.Text = $"{FormatTime(position)} / {FormatTime(duration)}";
    }

    private static string FormatTime(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");

    private void UpdatePlayback()
    {
        PlaySymbol.Text = playing ? "\uE769" : "\uE768";
        spectrum?.SetTrack(Current?.Title ?? "Shalala", Current?.Artist ?? "");
        UpdateTrackInfo();
        FavoriteButton.IsEnabled = Current is not null;
        FavoriteButton.Content = Current is { } active && IsLiked(active) ? "\uEB52" : "\uEB51";
        UpdatePosition();
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Search.Focus();
            Search.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Search.IsKeyboardFocusWithin)
        {
            Search.Clear();
            e.Handled = true;
        }
        else if (e.Key == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt && back.Count > 0)
        {
            GoBack(); e.Handled = true;
        }
        else if (e.Key == Key.Space && e.OriginalSource is not (TextBox or Button or Slider))
        {
            OnPlay(sender, e);
            e.Handled = true;
        }
    }

    private void OnTitleDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source)
        {
            for (var element = source; element is not null && element != sender; element = VisualTreeHelper.GetParent(element))
                if (element is Button or TextBox or Slider) return;
        }
        if (e.ClickCount == 2) ToggleMaximize();
        else if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximize(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
}
