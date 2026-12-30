using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace Shalala;

public partial class MainWindow
{
    private sealed record PlaylistChoice(string Title, ItemKey? Key = null, string? File = null);

    private void ChoosePlaylistTracks(CloudLibrary cloud, Playlist playlist)
    {
        if (writingList || cloud != CloudLibrary.Active) return;
        var dialog = new Window
        {
            Owner = this, Title = "Добавить треки · " + playlist.Name,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 690, Height = 575, MinWidth = 500, MinHeight = 440,
            Background = Brush("#21131a"), Foreground = Brushes.White,
            FontFamily = FontFamily, FontSize = FontSize
        };
        var layout = new DockPanel { Margin = new Thickness(22) };
        dialog.Content = layout;
        var sources = new WrapPanel();
        DockPanel.SetDock(sources, Dock.Top); layout.Children.Add(sources);
        var searchPanel = new DockPanel { Margin = new Thickness(0, 7, 0, 12) };
        DockPanel.SetDock(searchPanel, Dock.Top); layout.Children.Add(searchPanel);
        var query = new TextBox { Padding = new Thickness(8), MaxLength = 200 };
        AutomationProperties.SetName(query, "Поиск треков");
        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brush("#efc9d1") };
        footer.Children.Add(new ScrollViewer { MaxHeight = 105, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = status });
        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        footer.Children.Add(actions);
        var results = new ListBox
        {
            SelectionMode = SelectionMode.Extended,
            Background = Brush("#38242c"), Foreground = Brushes.White, BorderThickness = new Thickness(0)
        };
        AutomationProperties.SetName(results, "Треки для добавления в плейлист");
        layout.Children.Add(results);

        var resolvedFiles = new Dictionary<string, ItemKey>(StringComparer.OrdinalIgnoreCase);
        var choices = Array.Empty<PlaylistChoice>();
        CancellationTokenSource? search = null;
        bool fromLibrary = false, busy = false, changed = false;
        Button MakeButton(string title, bool primary = false)
        {
            return new Button
            {
                Content = title,
                Style = (Style)FindResource(typeof(Button)),
                Margin = new Thickness(0, 0, 6, 6),
                Background = Brush(primary ? "#d72246" : "#26ffccd6")
            };
        }

        var catalog = MakeButton("Каталог");
        var personal = MakeButton("Личная фонотека");
        var local = MakeButton("Файлы с компьютера…");
        sources.Children.Add(catalog); sources.Children.Add(personal);
        sources.Children.Add(local);
        var find = MakeButton("Найти");
        DockPanel.SetDock(find, Dock.Right); searchPanel.Children.Add(find); searchPanel.Children.Add(query);
        var add = MakeButton("Добавить выбранные", true);
        var close = MakeButton("Готово");
        close.IsCancel = true;
        actions.Children.Add(add); actions.Children.Add(close);
        catalog.Click += (_, _) => ShowSource(false, true);
        personal.Click += (_, _) => ShowSource(true, true);
        local.Click += (_, _) => PickFiles();
        find.Click += (_, _) => _ = FindTracks();
        add.Click += (_, _) => _ = AddSelected();
        results.SelectionChanged += (_, _) => add.IsEnabled = !busy && results.SelectedItems.Count > 0;
        query.KeyDown += (_, args) =>
        {
            if (args.Key != System.Windows.Input.Key.Enter) return;
            args.Handled = true;
            _ = FindTracks();
        };
        query.TextChanged += (_, _) =>
        {
            search?.Cancel();
            if (fromLibrary) ShowPersonal();
            else
            {
                ShowChoices([]);
                status.Text = "Введите название трека или имя исполнителя и нажмите «Найти».";
            }
        };
        dialog.Closing += (_, args) => args.Cancel = busy;
        dialog.Closed += (_, _) => search?.Cancel();
        dialog.Loaded += (_, _) => query.Focus();

        ItemKey? GetKey(PlaylistChoice choice)
        {
            if (choice.Key is not null) return choice.Key;
            return choice.File != null ? resolvedFiles.GetValueOrDefault(choice.File) : null;
        }

        bool Contains(ItemKey? item)
        {
            if (item == null) return false;
            var current = cloud.Lists.Playlists.FirstOrDefault(p => p.Id == playlist.Id);
            return current?.Items.Any(i => cloud.SamePlaylistSource(i.Track, i.Audio, item.Track, item.Audio)) == true;
        }

        void ShowChoices(PlaylistChoice[] items)
        {
            choices = items;
            results.Items.Clear();
            foreach (var choice in items)
            {
                bool exists = Contains(GetKey(choice));
                results.Items.Add(new ListBoxItem
                {
                    Content = exists ? choice.Title + " · Уже в плейлисте" : choice.Title,
                    ToolTip = choice.File ?? choice.Title,
                    Tag = choice,
                    IsEnabled = !exists,
                    Padding = new Thickness(8, 6, 8, 6)
                });
            }
            add.IsEnabled = false;
        }

        void ShowPersonal()
        {
            var filter = query.Text.Trim();
            var items = cloud.Songs.Select(song => new PlaylistChoice(
                string.IsNullOrWhiteSpace(song.Artist) ? song.Title : song.Artist + " — " + song.Title,
                SongKey(song)))
                .Where(choice => choice.Title.Contains(filter, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            ShowChoices(items);
            status.Text = items.Length > 0 ? "" : filter.Length > 0 ? "Совпадений нет." : "В личной фонотеке пока нет записей.";
        }

        void ShowSource(bool library, bool focus)
        {
            search?.Cancel();
            fromLibrary = library;
            local.Background = Brush("#26ffccd6");
            catalog.Background = Brush(library ? "#26ffccd6" : "#d72246");
            personal.Background = Brush(library ? "#d72246" : "#26ffccd6");
            searchPanel.Visibility = Visibility.Visible;
            find.Visibility = library ? Visibility.Collapsed : Visibility.Visible;
            query.Clear();
            if (library) ShowPersonal();
            else
            {
                ShowChoices([]);
                status.Text = "Введите название трека или имя исполнителя и нажмите «Найти».";
            }
            if (focus) query.Focus();
        }

        async Task FindTracks()
        {
            if (fromLibrary || searchPanel.Visibility != Visibility.Visible || busy) return;
            var input = query.Text.Trim();
            if (input.Length == 0) return;
            search?.Cancel();
            using var request = new CancellationTokenSource();
            search = request;
            ShowChoices([]);
            status.Text = "Поиск в каталоге…";
            try
            {
                var data = await cloud.CatalogAsync(new Route("search", input).Query, request.Token);
                request.Token.ThrowIfCancellationRequested();
                var available = await cloud.ResolveAsync(data.Tracks, request.Token);
                request.Token.ThrowIfCancellationRequested();
                var items = data.Tracks.DistinctBy(track => track.Id)
                    .OrderByDescending(track => available.ContainsKey(track.Id))
                    .Select(track =>
                    {
                        var title = string.IsNullOrWhiteSpace(track.Credit) ? track.Name : track.Credit + " — " + track.Name;
                        return new PlaylistChoice(available.ContainsKey(track.Id) ? title : title + " · Нет аудио", new(track.Id, null));
                    }).ToArray();
                ShowChoices(items);
                status.Text = items.Length == 0 ? "Совпадений нет." :
                    $"Можно слушать {available.Count} из {items.Length}. Для выбора нескольких треков удерживайте Ctrl или Shift.";
            }
            catch (Exception) when (request.IsCancellationRequested) { }
            catch (Exception) { status.Text = "Не удалось выполнить поиск в каталоге. Попробуйте ещё раз."; }
            finally { if (search == request) search = null; }
        }

        void PickFiles()
        {
            var files = new OpenFileDialog
            {
                Title = "Выбрать аудиофайлы для плейлиста", Multiselect = true,
                Filter = "Аудиофайлы|*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg;*.opus;*.mp4|Все файлы|*.*"
            };
            if (files.ShowDialog(dialog) != true) return;
            search?.Cancel();
            catalog.Background = personal.Background = Brush("#26ffccd6");
            local.Background = Brush("#d72246");
            searchPanel.Visibility = Visibility.Collapsed;
            ShowChoices(files.FileNames.Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(file => new PlaylistChoice(Path.GetFileName(file), File: file)).ToArray());
            foreach (ListBoxItem row in results.Items)
                if (row.IsEnabled) row.IsSelected = true;
            status.Text = "Новые файлы попадут в фонотеку " + cloud.Email + ". AcoustID получает отпечаток и длительность. При неуверенном результате Shazam получает отдельный отпечаток.";
        }

        async Task AddSelected()
        {
            if (busy || writingList || cloud != CloudLibrary.Active) return;
            var selected = results.SelectedItems.OfType<ListBoxItem>().Where(row => row.IsEnabled)
                .Select(row => (PlaylistChoice)row.Tag).ToArray();
            if (selected.Length == 0) return;
            busy = writingList = true;
            sources.IsEnabled = searchPanel.IsEnabled = results.IsEnabled = add.IsEnabled = close.IsEnabled = false;
            var outcomes = new List<string>();
            int added = 0, skipped = 0;
            bool expired = false;
            try
            {
                for (int i = 0; i < selected.Length; i++)
                {
                    var choice = selected[i];
                    status.Text = $"Добавление {i + 1} из {selected.Length} · {choice.Title}";
                    try
                    {
                        if (!cloud.Lists.Playlists.Any(p => p.Id == playlist.Id))
                        {
                            outcomes.Add("Плейлист удалён.");
                            break;
                        }
                        var key = GetKey(choice);
                        if (key == null && choice.File != null)
                        {
                            key = SongKey(await cloud.ResolveFileAsync(choice.File));
                            resolvedFiles[choice.File] = key;
                            changed = true;
                        }
                        if (key == null) continue;
                        if (Contains(key)) { skipped++; continue; }
                        await cloud.ChangeAsync(new { op = "add", id = playlist.Id, key.Track, key.Audio });
                        added++;
                        changed = true;
                    }
                    catch (SessionExpiredException) { expired = true; break; }
                    catch (ProfileException e) { outcomes.Add(choice.Title + " · " + e.Message); }
                    catch (IOException) when (choice.File != null) { outcomes.Add(choice.Title + " · Не удалось обработать файл."); }
                    catch (UnauthorizedAccessException) when (choice.File != null) { outcomes.Add(choice.Title + " · Нет доступа к файлу."); }
                    catch (Exception) { outcomes.Add(choice.Title + " · Не удалось подтвердить добавление."); }
                }
            }
            finally
            {
                busy = writingList = false;
                sources.IsEnabled = searchPanel.IsEnabled = results.IsEnabled = close.IsEnabled = true;
            }
            if (expired)
            {
                Expire(cloud);
                dialog.Close();
                return;
            }
            ShowChoices(choices);
            status.Text = string.Join("\n", new[] { $"Добавлено: {added}. Уже в плейлисте: {skipped}." }.Concat(outcomes));
        }

        ShowSource(false, false);
        dialog.ShowDialog();
        if (changed && cloud == CloudLibrary.Active) ApplyProfile();
    }
}
