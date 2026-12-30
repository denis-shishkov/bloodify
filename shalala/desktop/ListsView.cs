using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;

namespace Shalala;

public partial class MainWindow
{
    private Guid? selectedList;
    private bool writingList;
    private sealed record ItemKey(long? Track, Guid? Audio);
    private static ItemKey SongKey(Song song)
    {
        if (Guid.TryParse(song.Path.Split('=').Last(), out var audio) && song.Path == CloudLibrary.AudioPath(audio)) return new(null, audio);
        if (long.TryParse(song.Path.Split('/').Last(), out var track) && song.Path == CloudLibrary.CatalogPath(track)) return new(track, null);
        throw new InvalidOperationException("Неизвестный источник");
    }
    private bool IsLiked(Song song)
    {
        if (!IsStream(song.Path)) return favorites.Contains(song.Path);
        var key = SongKey(song);
        return key.Audio is Guid id ? CloudLibrary.Active.Lists.LikedAudio.Contains(id) :
            CloudLibrary.Active.Listener?.Favorites.Any(x => x.Kind == "track" && x.Id == key.Track) == true;
    }

    private async Task RestoreProfile(bool restore)
    {
        ConnectButton.IsEnabled = false;
        var cloud = new CloudLibrary();
        try
        {
            await cloud.RestoreAsync();
            cloud.Use(); ApplyProfile();
            if (restore && IsLoaded) RestorePlayback();
        }
        catch (SessionExpiredException) { cloud.Stop(); SetStatus("Сеанс истёк. Войдите снова."); }
        catch (Exception) { cloud.Stop(); SetStatus("Профиль недоступен. Проверьте соединение."); }
        finally { ConnectButton.IsEnabled = true; }
    }
    private void ApplyProfile()
    {
        var cloud = CloudLibrary.Active;
        cloud.RecognitionCompleted -= ApplyRecognition;
        cloud.RecognitionCompleted += ApplyRecognition;
        Closed -= StopSoundPollingOnClose;
        Closed += StopSoundPollingOnClose;
        library.RemoveAll(song => IsStream(song.Path));
        AddToLibrary(cloud.Songs);
        ConnectButton.Content = Label("⦿     " + cloud.DisplayName, 14);
        ConnectButton.ToolTip = cloud.Email;
        SetStatus(""); UpdatePlayback(); Render();
    }
    private void ApplyRecognition()
    {
        UpdateReviewBadge();
        var songs = CloudLibrary.Active.Songs.ToDictionary(s => s.Path);
        foreach (var list in new[] { library, queue, collection })
            for (int i = 0; i < list.Count; i++)
                if (songs.TryGetValue(list[i].Path, out var updated)) list[i] = updated;
        UpdatePlayback();
        if (writingList || Search.Text.Length != 0 || Mouse.LeftButton == MouseButtonState.Pressed ||
            page is Page.Catalog or Page.Picks) return;
        var offset = MainScroll.VerticalOffset;
        Render();
        MainScroll.ScrollToVerticalOffset(offset);
    }

    private void StopSoundPollingOnClose(object? sender, EventArgs e)
    {
        CloudLibrary.Active.RecognitionCompleted -= ApplyRecognition;
        CloudLibrary.Active.StopSoundPolling();
    }
    private bool EnsureProfile()
    {
        if (CloudLibrary.Connected) return true;
        if (!ConnectButton.IsEnabled) return false;
        if (new AccountWindow(this).ShowDialog() != true) return false;
        ApplyProfile(); RestorePlayback(); return true;
    }
    private void OnConnect(object sender, RoutedEventArgs e)
    {
        if (!CloudLibrary.Connected) { EnsureProfile(); return; }
        var menu = new ContextMenu();
        var cloud = CloudLibrary.Active;
        menu.Items.Add(new MenuItem { Header = cloud.Email, IsEnabled = false });
        var refresh = new MenuItem { Header = "Обновить фонотеку" };
        refresh.Click += async (_, _) =>
        {
            ConnectButton.IsEnabled = false;
            try { await cloud.RefreshAsync(); if (cloud == CloudLibrary.Active) ApplyProfile(); }
            catch (SessionExpiredException) { Expire(cloud); }
            catch (Exception) { SetStatus("Не удалось обновить профиль."); }
            finally { ConnectButton.IsEnabled = true; }
        };
        menu.Items.Add(refresh);
        var updates = new MenuItem { Header = "Что нового" };
        updates.Click += (_, _) => ShowNotes();
        menu.Items.Add(updates);
        var logout = new MenuItem { Header = "Выйти из Shalala" };
        logout.Click += (_, _) => Expire(cloud, false);
        menu.Items.Add(logout);
        menu.PlacementTarget = ConnectButton; menu.IsOpen = true;
    }
    private async void Expire(CloudLibrary cloud, bool expired = true)
    {
        if (!CloudLibrary.Connected || cloud != CloudLibrary.Active) return;
        SavePlayback();
        ConnectButton.IsEnabled = false;
        var task = CloudLibrary.LogoutAsync();
        browsing?.Cancel();
        player.Close(); playing = false; queue.Clear(); history.Clear(); currentIndex = -1;
        library.RemoveAll(song => IsStream(song.Path));
        collection.Clear(); collectionTitle = ""; selectedList = null;
        ConnectButton.Content = "⦿     Войти в Shalala"; ConnectButton.ToolTip = null;
        UpdatePlayback(); Navigate(Page.Home);
        SetStatus(expired ? "Сеанс истёк. Войдите снова." : "Вы вышли из профиля.");
        try { await task; }
        catch (SessionExpiredException) { }
        catch (Exception) { SetStatus("Не удалось подтвердить выход. Проверьте сеансы на сайте."); }
        finally { ConnectButton.IsEnabled = true; }
    }

    private string? ListName(string? initial = null)
    {
        var panel = new StackPanel { Margin = new Thickness(24) };
        var dialog = new Window
        {
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 400,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            Title = "Shalala",
            Content = panel,
            Background = Brush("#21131a"),
            Foreground = Brushes.White
        };
        panel.Children.Add(Heading(initial == null ? "Новый плейлист" : "Переименовать"));
        var name = new TextBox { Text = initial ?? "", MaxLength = 100, Padding = new Thickness(10), Margin = new Thickness(0, 6, 0, 14), FontSize = 16 };
        panel.Children.Add(name);
        var save = new Button
        {
            Content = initial == null ? "Создать" : "Сохранить",
            Padding = new Thickness(10),
            IsDefault = true,
            Background = Brush("#cd1d43"),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            IsEnabled = initial != null
        };
        save.Click += (_, _) => dialog.DialogResult = true;
        name.TextChanged += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        panel.Children.Add(save);
        dialog.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        return dialog.ShowDialog() == true ? name.Text.Trim() : null;
    }

    private async Task<bool> EditList(object command)
    {
        if (writingList || !CloudLibrary.Connected) return false;
        var cloud = CloudLibrary.Active;
        writingList = true;
        try
        {
            await cloud.ChangeAsync(command);
            if (cloud != CloudLibrary.Active) return false;
            if (selectedList != null && !cloud.Lists.Playlists.Any(l => l.Id == selectedList)) selectedList = null;
            UpdatePlayback(); SetStatus("Сохранено в Shalala");
            if (route != null || Search.Text.Length > 0) restoreOffset = MainScroll.VerticalOffset; Render(); return true;
        }
        catch (SessionExpiredException) { Expire(cloud); }
        catch (ProfileException e) { SetStatus(e.Message); }
        catch (Exception) { SetStatus("Изменения не подтверждены. Обновите профиль."); }
        finally { writingList = false; }
        return false;
    }
    private async Task CreateList(ItemKey? item = null)
    {
        var name = ListName();
        if (name == null) return;
        var known = CloudLibrary.Active.Lists.Playlists.Select(p => p.Id).ToHashSet();
        if (!await EditList(new { op = "create", name })) return;
        var list = CloudLibrary.Active.Lists.Playlists.FirstOrDefault(l => !known.Contains(l.Id) && l.Name == name);
        if (list == null) return;
        if (item != null) await EditList(new { op = "add", id = list.Id, item.Track, item.Audio });
        else { selectedList = list.Id; Render(); MainScroll.ScrollToTop(); }
    }
    private Button UploadButton(Song song)
    {
        var button = new Button { Content = "↑", FontSize = 18, ToolTip = "Загрузить в личную фонотеку", Padding = new Thickness(5) };
        button.Click += async (_, _) =>
        {
            if (!EnsureProfile()) return;
            var cloud = CloudLibrary.Active;
            if (MessageBox.Show(this, $"Загрузить «{song.Title}» в личную фонотеку {cloud.Email} на preview.shalala.ru? Запись будет доступна всем, у кого есть доступ к этому профилю. AcoustID получает отпечаток и длительность. При неуверенном результате Shazam получает отдельный отпечаток.", "Загрузка в Shalala", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            button.IsEnabled = false;
            SetStatus("Загрузка в профиль…");
            try
            {
                var item = SongKey(await cloud.ResolveFileAsync(song.Path));
                if (cloud != CloudLibrary.Active) return;
                ApplyProfile();
                SetStatus(item.Track != null ? "Трек найден в каталоге." :
                    item.Audio is Guid audio && cloud.GetSoundStatus(CloudLibrary.AudioPath(audio))?.Pending == true
                        ? "Запись в фонотеке профиля. Ищем совпадение по звуку."
                        : "Запись в фонотеке профиля.");
                ChooseList(item, ListsNav);
            }
            catch (SessionExpiredException) { Expire(cloud); }
            catch (ProfileException e) { SetStatus(e.Message); }
            catch (Exception) { if (cloud == CloudLibrary.Active) SetStatus("Не удалось подтвердить загрузку. Обновите профиль."); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }
    private Button AddButton(ItemKey item)
    {
        var button = new Button { Content = "＋", FontSize = 19, ToolTip = "Добавить в плейлист", Padding = new Thickness(6, 4, 6, 4) };
        button.Click += (_, _) =>
        {
            if (!EnsureProfile()) return;
            ChooseList(item, button);
        };
        return button;
    }
    private void ChooseList(ItemKey item, Button button)
    {
        var menu = new ContextMenu();
        var create = new MenuItem { Header = "＋  Новый плейлист" };
        create.Click += async (_, _) => await CreateList(item);
        menu.Items.Add(create);
        foreach (var list in CloudLibrary.Active.Lists.Playlists)
        {
            var exists = list.Items.Any(i => CloudLibrary.Active.SamePlaylistSource(i.Track, i.Audio, item.Track, item.Audio));
            var add = new MenuItem { Header = (exists ? "✓  " : "") + list.Name, IsEnabled = !exists };
            add.Click += async (_, _) => await EditList(new { op = "add", id = list.Id, item.Track, item.Audio });
            menu.Items.Add(add);
        }
        menu.PlacementTarget = button.IsLoaded ? button : ListsNav; menu.IsOpen = true;
    }
    private async void RenderLists(CancellationToken token)
    {
        PageTitle.Text = "Плейлисты";
        var cloud = CloudLibrary.Active;
        if (!CloudLibrary.Connected)
        {
            Note("Войдите в профиль, чтобы создавать плейлисты и слушать их на других устройствах.");
            var login = Chip("Войти в Shalala", () => EnsureProfile(), true);
            login.HorizontalAlignment = HorizontalAlignment.Left; CatalogRows.Children.Add(login); return;
        }
        try
        {
            var lists = cloud.Lists.Playlists;
            var list = lists.FirstOrDefault(l => l.Id == selectedList);
            var actions = new WrapPanel();
            CatalogRows.Children.Add(actions);
            if (list == null)
            {
                actions.Children.Add(Chip("＋ Новый плейлист", () => _ = CreateList(), true));
                actions.Children.Add(Chip("Обновить", () => _ = RefreshLists(cloud)));
                if (lists.Length == 0) Note("Создайте первый плейлист. Кнопка ＋ рядом с треком добавит его в список.");
                foreach (var p in lists)
                {
                    var card = Chip("♫     " + p.Name + "     ·     " + p.Items.Length, () => { selectedList = p.Id; Render(); MainScroll.ScrollToTop(); });
                    card.HorizontalContentAlignment = HorizontalAlignment.Left; card.Height = 52;
                    CatalogRows.Children.Add(card);
                }
                return;
            }
            var id = list.Id;
            PageTitle.Text = list.Name;
            actions.Children.Add(Chip("‹  Все плейлисты", () => { selectedList = null; Render(); }));
            actions.Children.Add(Chip("＋ Добавить треки", () => ChoosePlaylistTracks(cloud, list), true));
            actions.Children.Add(Chip("Переименовать", () => { var name = ListName(list.Name); if (name != null) _ = EditList(new { op = "rename", id, name }); }));
            actions.Children.Add(Chip("Удалить", () =>
            {
                if (MessageBox.Show(this, "Удалить плейлист «" + list.Name + "»? Записи останутся в фонотеке.", "Shalala", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                    _ = EditList(new { op = "delete", id });
            }));
            if (list.Items.Length == 0) { Note("В плейлисте пока нет треков."); return; }
            var sources = await cloud.ResolveAsync(list.Items.Where(i => i.Track.HasValue).Select(i => new Entry(i.Track!.Value, i.Name, Artists: [new(0, i.Artist)])).ToArray(), token);
            token.ThrowIfCancellationRequested();
            var entries = list.Items.Select(i => i.Track is long track ? sources.GetValueOrDefault(track) :
                cloud.Songs.FirstOrDefault(s => i.Audio.HasValue && s.Path == CloudLibrary.AudioPath(i.Audio.Value))).ToArray();
            var songs = entries.OfType<Song>().ToList();
            if (songs.Count > 0) actions.Children.Add(Chip("▶  Слушать · " + songs.Count, () => PlaySet(songs, 0), true));
            for (int i = 0, pos = 0; i < list.Items.Length; i++)
            {
                var item = list.Items[i]; var song = entries[i]; var index = pos;
                if (song != null) pos++;
                var row = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
                void Edit(string op, string icon, string tip, bool enabled = true)
                {
                    var b = Chip(icon, () => _ = EditList(new { op, id, item.Track, item.Audio }));
                    b.ToolTip = tip; b.IsEnabled = enabled;
                    DockPanel.SetDock(b, Dock.Right); row.Children.Add(b);
                }
                Edit("remove", "×", "Убрать из плейлиста");
                var details = InfoButton(song ?? new Song(item.Name, item.Artist,
                    item.Track is long trackId ? CloudLibrary.CatalogPath(trackId) : CloudLibrary.AudioPath(item.Audio!.Value)));
                DockPanel.SetDock(details, Dock.Right);
                row.Children.Add(details);
                EnableReorder(row, list, i);
                var text = string.IsNullOrWhiteSpace(item.Artist) ? item.Name : item.Artist + " — " + item.Name;
                if (song != null && item.Audio != null)
                    text = string.IsNullOrEmpty(song.Artist) ? song.Title : song.Artist + " — " + song.Title;
                var play = Chip((song == null ? "Нет аудио   " : "▶   ") + text, () => PlaySet(songs, index));
                play.HorizontalContentAlignment = HorizontalAlignment.Left; play.IsHitTestVisible = song != null; play.Focusable = song != null; play.ToolTip = text;
                row.Children.Add(play);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) Note("Не удалось проверить доступность записей."); }
    }
    private async Task RefreshLists(CloudLibrary cloud)
    {
        try { await cloud.ReadListsAsync(); if (cloud == CloudLibrary.Active) Render(); }
        catch (SessionExpiredException) { Expire(cloud); }
        catch (Exception) { SetStatus("Не удалось обновить плейлисты."); }
    }
}
