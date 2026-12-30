using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Shalala;

public partial class MainWindow
{
    private sealed record Route(string Kind, string Title, long Id = 0, int Page = 1, int Disc = 1, string Letter = "")
    {
        public string Query => Kind == "search" ? "q=" + Uri.EscapeDataString(Title)
            : $"kind={Kind}&id={Id}&page={Page}&discography={Disc}&letter={Uri.EscapeDataString(Letter)}";
    }
    private Route? route;
    private readonly Stack<(Page Page, Route? Route, string Search, double Offset)> back = new();
    private CancellationTokenSource? browsing;
    private SpectrumWindow? spectrum;
    private bool savingPreference;

    private void OnSpectrum(object sender, RoutedEventArgs args)
    {
        if (spectrum != null) { spectrum.Activate(); return; }
        spectrum = new SpectrumWindow(player) { Owner = this };
        spectrum.SetTrack(Current?.Title ?? "Shalala", Current?.Artist ?? "");
        spectrum.Closed += (_, _) => spectrum = null;
        spectrum.Show();
    }
    private void Follow(Route target)
    {
        back.Push((page, route, Search.Text, MainScroll.VerticalOffset));
        page = target.Kind is "mix" or "discovery" or "familiar" ? Page.Picks : Page.Catalog;
        route = target;
        changingSearch = true;
        Search.Clear();
        SearchPlaceholder.Visibility = Visibility.Visible;
        changingSearch = false;
        Render();
        MainScroll.ScrollToTop();
    }
    private double restoreOffset;
    private void GoBack()
    {
        if (!back.TryPop(out var previous)) return;
        page = previous.Page; route = previous.Route;
        changingSearch = true; Search.Text = previous.Search; changingSearch = false;
        SearchPlaceholder.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        restoreOffset = previous.Offset;
        Render();
    }
    private TextBlock Heading(string title) => new() { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 21, Margin = new Thickness(0, 19, 0, 10) };
    private Button Chip(string title, Action click, bool selected = false)
    {
        var b = new Button
        {
            Content = title,
            Margin = new Thickness(0, 0, 6, 6),
            Padding = new Thickness(12, 7, 12, 7),
            Background = Brush(selected ? "#d72246" : "#26ffccd6")
        };
        b.Click += (_, _) => click();
        return b;
    }
    private void Note(string text) => CatalogRows.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 9, 0, 10), Foreground = (Brush)FindResource("Muted") });

    private Button Heart(string kind, long id, string name)
    {
        bool liked = CloudLibrary.Active.Listener?.Favorites.Any(x => x.Kind == kind && x.Id == id) == true;
        var heart = new Button
        {
            Content = liked ? "♥" : "♡",
            FontSize = 21,
            Foreground = liked ? (Brush)FindResource("Accent") : Brushes.White,
            ToolTip = (liked ? "Удалить из избранного профиля · " : "В избранное профиля · ") + name,
            Padding = new Thickness(9, 4, 9, 4)
        };
        heart.Click += (_, _) => ToggleProfileFavorite(kind, id);
        return heart;
    }
    private async void ToggleProfileFavorite(string kind, long id)
    {
        if (savingPreference) return;
        if (!EnsureProfile()) return;
        var cloud = CloudLibrary.Active;
        var liked = cloud.Listener?.Favorites.Any(x => x.Kind == kind && x.Id == id) == true;
        savingPreference = true;
        try
        {
            await cloud.FavoriteAsync(kind, id, !liked);
            SetStatus(liked ? "Убрано из избранного профиля" : "Рекомендации обновлены");
            restoreOffset = MainScroll.VerticalOffset;
            UpdatePlayback();
            Render();
        }
        catch (SessionExpiredException) { Expire(cloud); }
        catch (Exception) { SetStatus("Не удалось обновить избранное. Проверьте подключение профиля."); }
        finally { savingPreference = false; }
    }

    private async Task BrowseAsync(Route view, CancellationToken token)
    {
        var offset = restoreOffset; restoreOffset = 0;
        var cloud = CloudLibrary.Active;
        var loading = Label("Загружаем…", 14, (Brush)FindResource("Muted"));
        if (back.Count > 0)
        {
            var b = Chip("‹  Назад", GoBack); b.HorizontalAlignment = HorizontalAlignment.Left; CatalogRows.Children.Add(b);
        }
        CatalogRows.Children.Add(loading);
        try
        {
            if (view.Kind == "search") await Task.Delay(280, token);
            CatalogData data;
            if (view.Kind is "mix" or "discovery" or "familiar" or "favorites")
            {
                if (!CloudLibrary.Connected)
                {
                    Note("Подключите профиль, чтобы получать рекомендации по избранному и импортированным спискам.");
                    var login = Chip("Подключить Shalala", () => OnConnect(this, new RoutedEventArgs()), true);
                    login.HorizontalAlignment = HorizontalAlignment.Left; CatalogRows.Children.Add(login); return;
                }
                await cloud.LoadProfile(token);
                var user = cloud.Listener!;
                if (user.Offline) Note("Каталог профиля временно недоступен.");
                if (view.Kind == "favorites")
                {
                    CatalogRows.Children.Add(Heading(view.Title));
                    data = new CatalogData
                    {
                        Artists = user.Favorites.Where(f => f.Kind == "artist" && f.Item != null).Select(f => f.Item!).ToArray(),
                        Tracks = user.Favorites.Where(f => f.Kind == "track" && f.Item != null).Select(f => f.Item!).ToArray()
                    };
                }
                else
                {
                    var tabs = new WrapPanel();
                    foreach (var option in new[] { new Route("mix", "Для вас"), new Route("discovery", "Открытия"), new Route("familiar", "Знакомые артисты") })
                        tabs.Children.Add(Chip(option.Title, () => { if (view.Kind != option.Kind) Follow(option); }, option.Kind == view.Kind));
                    CatalogRows.Children.Add(tabs);
                    var picks = user.Picks?.GetValueOrDefault(view.Kind) ?? [];
                    data = new CatalogData { Tracks = picks.Select(p => p.Item with { Reason = p.Reason }).ToArray() };
                    if (picks.Length == 0)
                    {
                        Note("Здесь пока нет рекомендаций. Отметьте любимых артистов или треки сердцем в каталоге.");
                        data = new CatalogData { Artists = user.Suggestions ?? [] };
                        var more = Chip("Открыть каталог", () => Follow(new("home", "Каталог Shalala")));
                        more.HorizontalAlignment = HorizontalAlignment.Left; CatalogRows.Children.Add(more);
                    }
                }
            }
            else data = await cloud.CatalogAsync(view.Query, token);
            token.ThrowIfCancellationRequested();
            if (view.Kind == "tracks") data.Tracks = [new Entry(view.Id, data.Name ?? view.Title, Artists: data.Artists)];
            var playable = await cloud.ResolveAsync(data.Tracks, token);
            token.ThrowIfCancellationRequested();
            if (view.Kind == "home")
            {
                var letters = new WrapPanel();
                foreach (var letter in new[] { "" }.Concat(data.Letters))
                    letters.Children.Add(Chip(letter == "" ? "Все" : letter.ToUpperInvariant(), () => Follow(view with { Letter = letter, Page = 1 }), letter == view.Letter));
                CatalogRows.Children.Add(letters);
            }
            if (view.Kind == "artists")
            {
                var actions = new WrapPanel();
                actions.Children.Add(Heart("artist", view.Id, view.Title));
                actions.Children.Add(Label("Избранное профиля", 13));
                CatalogRows.Children.Add(actions);
            }
            if (view.Kind == "search" && (data.Tracks.Length + data.Artists.Length + data.Albums.Length > 0))
            {
                ShowSearch(view, data, playable);
                return;
            }
            if (view.Kind == "artists" && data.Albums.Length > 0)
            {
                var jump = Chip("Дискография  ↓", () =>
                {
                    var heading = CatalogRows.Children.OfType<TextBlock>().FirstOrDefault(t => t.Text == "Альбомы");
                    if (heading != null) MainScroll.ScrollToVerticalOffset(MainScroll.VerticalOffset + heading.TranslatePoint(new Point(), MainScroll).Y);
                });
                jump.HorizontalAlignment = HorizontalAlignment.Left;
                CatalogRows.Children.Add(jump);
            }
            if (data.Tracks.Length > 0) ShowTracks(view, data.Tracks, playable);
            if (view.Kind == "artists") Pager(view, false, data.More);
            ShowCards(data.Artists, "artists", view.Kind == "home" ? "Исполнители" : "Артисты");
            if (view.Kind == "home") Pager(view, false, data.More);
            ShowCards(data.Albums, "albums", "Альбомы");
            if (view.Kind == "artists") Pager(view, true, data.MoreAlbums);
            ShowCards(data.Similar, "artists", "Похожие исполнители");
            ShowTags(data.Tags);
            if (view.Kind == "search" && TrackRows.Children.Count == 0 && data.Artists.Length + data.Albums.Length + data.Tracks.Length + data.Tags.Length == 0)
                Note("В общем каталоге совпадений нет.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SessionExpiredException) when (!token.IsCancellationRequested) { Expire(cloud); }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            Note("Не удалось загрузить данные. Проверьте подключение к Shalala.");
            var retry = Chip("Повторить", Render); retry.HorizontalAlignment = HorizontalAlignment.Left; CatalogRows.Children.Add(retry);
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally
        {
            CatalogRows.Children.Remove(loading);
            if (offset > 0 && !token.IsCancellationRequested) MainScroll.ScrollToVerticalOffset(offset);
        }
    }

    private void ShowTags(Entry[] tags)
    {
        if (tags.Length == 0) return;
        CatalogRows.Children.Add(Heading("Жанры и стили"));
        var links = new WrapPanel();
        foreach (var tag in tags) links.Children.Add(Chip(tag.Name, () => Follow(new("tags", tag.Name, tag.Id))));
        CatalogRows.Children.Add(links);
    }

    private void ShowSearch(Route view, CatalogData data, Dictionary<long, Song> playable)
    {
        var filters = new WrapPanel();
        CatalogRows.Children.Add(filters);
        var first = CatalogRows.Children.Count;
        var options = new List<(string Title, int Count)> { ("Все", 1), ("Можно слушать", playable.Count), ("Исполнители", data.Artists.Length), ("Альбомы", data.Albums.Length), ("Треки", data.Tracks.Length), ("Жанры", data.Tags.Length) };
        void Choose(string filter)
        {
            while (CatalogRows.Children.Count > first) CatalogRows.Children.RemoveAt(first);
            filters.Children.Clear();
            foreach (var (label, count) in options.Where(x => x.Count > 0))
                filters.Children.Add(Chip(label, () => Choose(label), label == filter));
            var all = filter == "Все";
            if (all || filter == "Исполнители") ShowCards(all ? data.Artists.Take(3).ToArray() : data.Artists, "artists", "Исполнители");
            if (all || filter == "Альбомы") ShowCards(all ? data.Albums.Take(4).ToArray() : data.Albums, "albums", "Альбомы");
            if (all || filter == "Можно слушать" || filter == "Треки")
            {
                var tracks = data.Tracks.Where(t => filter != "Можно слушать" || playable.ContainsKey(t.Id))
                    .OrderByDescending(t => playable.ContainsKey(t.Id)).ToArray();
                if (tracks.Length > 0) ShowTracks(view, tracks, playable);
            }
            if (all || filter == "Жанры") ShowTags(data.Tags);
        }
        Choose("Все");
    }
    private void Pager(Route view, bool albums, bool more)
    {
        int n = albums ? view.Disc : view.Page;
        if (!more && n == 1) return;
        var row = new WrapPanel { Margin = new Thickness(0, 10, 0, 4) };
        void Jump(int i) => Follow(albums ? view with { Disc = i } : view with { Page = i });
        if (n > 1) row.Children.Add(Chip("‹  Предыдущая", () => Jump(n - 1)));
        row.Children.Add(Label($"Страница {n}    ", 13));
        if (more) row.Children.Add(Chip("Следующая  ›", () => Jump(n + 1)));
        CatalogRows.Children.Add(row);
    }
    private void ShowCards(Entry[] items, string kind, string heading)
    {
        if (items.Length == 0) return;
        CatalogRows.Children.Add(Heading(heading));
        var grid = new UniformGrid { Columns = kind == "albums" ? 4 : 3 };
        foreach (var item in items)
        {
            var content = new DockPanel();
            bool album = kind == "albums";
            var art = new Border { Child = new ArtTile((int)(item.Id % 79)), Height = album ? 126 : 48, Margin = album ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 9, 0) };
            if (!album) art.Width = 48;
            _ = CloudLibrary.Active.LoadArtAsync(art, kind, item.Id, browsing!.Token);
            DockPanel.SetDock(art, album ? Dock.Top : Dock.Left); content.Children.Add(art);
            var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            lines.Children.Add(Label(item.Name, 14));
            var subtitle = string.Join(" · ", new[] { item.Credit, item.Country, item.Year?.ToString() }.Where(s => !string.IsNullOrEmpty(s)));
            if (subtitle.Length > 0) lines.Children.Add(Label(subtitle, 12, (Brush)FindResource("Muted")));
            content.Children.Add(lines);
            var card = new Button { Content = content, HorizontalContentAlignment = HorizontalAlignment.Stretch, ToolTip = item.Name, Background = Brush("#14ffe4e8"), Padding = new Thickness(6), Margin = new Thickness(0, 0, 9, 9) };
            card.Click += (_, _) => Follow(new(kind, item.Name, item.Id));
            grid.Children.Add(card);
        }
        CatalogRows.Children.Add(grid);
    }
    private void ShowTracks(Route view, Entry[] tracks, Dictionary<long, Song> playable)
    {
        var songs = tracks.Where(t => playable.ContainsKey(t.Id)).Select(t => playable[t.Id]).DistinctBy(s => s.Path).ToList();
        var group = new DockPanel { Margin = new Thickness(0, 14, 0, 8) };
        if (songs.Count > 0)
        {
            var play = Chip($"▶  Слушать · {songs.Count}", () => PlaySet(songs, 0), true);
            DockPanel.SetDock(play, Dock.Right); group.Children.Add(play);
        }
        group.Children.Add(Label($"Треки · {tracks.Length}", 20)); CatalogRows.Children.Add(group);
        foreach (var t in tracks)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4), Background = Brush("#12ffb7c9") };
            var heart = Heart("track", t.Id, t.Name); DockPanel.SetDock(heart, Dock.Right); row.Children.Add(heart);
            var details = InfoButton(new Song(t.Name, t.Credit, CloudLibrary.CatalogPath(t.Id)));
            DockPanel.SetDock(details, Dock.Right); row.Children.Add(details);
            var plus = AddButton(new(t.Id, null));
            DockPanel.SetDock(plus, Dock.Right); row.Children.Add(plus);
            var has = playable.TryGetValue(t.Id, out var song);
            var action = new Button { Content = has ? "▶" : "Нет аудио", IsEnabled = has, Width = 90, ToolTip = has ? "Слушать " + t.Name : "Запись недоступна", FontSize = has ? 18 : 12 };
            if (song != null) action.Click += (_, _) => PlaySet(songs, songs.FindIndex(s => s.Path == song.Path));
            row.Children.Add(action);
            var text = new StackPanel();
            text.Children.Add(Label(t.Name, 15));
            text.Children.Add(Label(string.Join(" · ", new[] { t.Credit, t.Reason }.Where(s => !string.IsNullOrEmpty(s))), 12, (Brush)FindResource("Muted")));
            var info = new Button { Content = text, HorizontalContentAlignment = HorizontalAlignment.Stretch, ToolTip = view.Kind == "tracks" ? t.Name : "Карточка трека" };
            if (view.Kind == "tracks" && !has) info.IsHitTestVisible = false;
            info.Click += (_, _) => { if (view.Kind != "tracks") Follow(new("tracks", t.Name, t.Id)); else if (song != null) PlaySet(songs, 0); };
            row.Children.Add(info);
            CatalogRows.Children.Add(row);
        }
    }
}
