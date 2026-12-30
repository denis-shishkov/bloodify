using System.Diagnostics;
using System.IO;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Shalala;

public sealed partial class CloudLibrary
{
    internal async Task<Dictionary<string, string>> TrackInfoAsync(Song song)
    {
        var tags = new Dictionary<string, string>();
        Guid? audio = null;
        long? track = null;
        if (Guid.TryParse(song.Path.Split('=').Last(), out var id) && song.Path == AudioPath(id)) audio = id;
        else if (long.TryParse(song.Path.Split('/').Last(), out var key) && song.Path == CatalogPath(key)) track = key;
        else tags = await Task.Run(() => LocalTags.Read(song.Path));
        try
        {
            var artist = tags.GetValueOrDefault("artist") ?? song.Artist;
            var title = tags.GetValueOrDefault("title") ?? song.Title;
            if (audio != null || track != null || !string.IsNullOrWhiteSpace(artist))
            {
                if (csrf == null) csrf = (await client.GetFromJsonAsync<JsonElement>("listener/state")).GetProperty("csrf").GetString();
                var extra = await PostAsync<Dictionary<string, string>>("track-info", new
                {
                    audio, track, title, artist, album = tags.GetValueOrDefault("album")
                });
                foreach (var pair in extra) tags.TryAdd(pair.Key, pair.Value);
            }
        }
        catch (Exception) { tags["offline"] = "1"; }
        tags.TryAdd("title", song.Title);
        tags.TryAdd("artist", song.Artist);
        return tags;
    }
}

public partial class MainWindow
{
    private Song? infoSong;
    private Task<Dictionary<string, string>>? nowDetails;
    private CancellationTokenSource? coverRequest;
    private KaraokeWindow? karaoke;

    private Button InfoButton(Song song)
    {
        var button = new Button { Style = (Style)FindResource("Icon"), Content = "\uE946", ToolTip = "О треке, клипы и текст" };
        button.Click += (_, _) => ShowTrackInfo(song);
        return button;
    }

    private static async Task Cover(Border target, Dictionary<string, string> tags, CancellationToken token)
    {
        if (tags.TryGetValue("cover", out var uri) && uri.StartsWith("data:image/") && uri.Contains(";base64,"))
        {
            try
            {
                var image = await Task.Run(() =>
                {
                    using var bytes = new MemoryStream(Convert.FromBase64String(uri[(uri.IndexOf(',') + 1)..]));
                    var art = new BitmapImage();
                    art.BeginInit();
                    art.StreamSource = bytes;
                    art.DecodePixelWidth = 480;
                    art.CacheOption = BitmapCacheOption.OnLoad;
                    art.EndInit();
                    art.Freeze();
                    return art;
                }, token);
                if (token.IsCancellationRequested) return;
                target.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
                target.Child = null;
                return;
            }
            catch (Exception) { }
        }
        if (long.TryParse(tags.GetValueOrDefault("albumId"), out var album))
            await CloudLibrary.Active.LoadArtAsync(target, "albums", album, token);
        if (!token.IsCancellationRequested && target.Child != null &&
            Uri.TryCreate(tags.GetValueOrDefault("releaseArt"), UriKind.Absolute, out var coverUrl))
            await CloudLibrary.Active.LoadArtAsync(target, "albums", 0, token, coverUrl);
        if (!token.IsCancellationRequested && target.Child != null &&
            long.TryParse(tags.GetValueOrDefault("artistId"), out var artist))
            await CloudLibrary.Active.LoadArtAsync(target, "artists", artist, token);
    }

    private readonly SemaphoreSlim collectionArtSlots = new(3);

    private async Task LoadCollectionCover(Border target, Song song, CancellationToken token)
    {
        try
        {
            await collectionArtSlots.WaitAsync(token);
            try
            {
                var data = IsStream(song.Path) ? await CloudLibrary.Active.TrackInfoAsync(song)
                    : await Task.Run(() => LocalTags.Read(song.Path), token);
                if (!token.IsCancellationRequested) await Cover(target, data, token);
            }
            finally { collectionArtSlots.Release(); }
        }
        catch (Exception) { }
    }

    private async void UpdateTrackInfo()
    {
        if (infoSong == Current && coverRequest != null) return;
        karaoke?.Close();
        coverRequest?.Cancel();
        coverRequest?.Dispose();
        coverRequest = new CancellationTokenSource();
        var token = coverRequest.Token;
        var song = infoSong = Current;
        KaraokeButton.IsEnabled = song != null;
        NowTitle.Text = song?.Title ?? "Музыка с устройства";
        NowArtist.Text = song == null ? "Добавьте аудиофайлы" : DisplayArtist(ArtistName(song));
        NowArt.Background = ArtTile.Gradient(0);
        NowArt.Child = new ArtTile(0);
        nowDetails = song == null ? null : CloudLibrary.Active.TrackInfoAsync(song);
        if (nowDetails == null) return;
        try
        {
            var tags = await nowDetails;
            if (token.IsCancellationRequested) return;
            NowTitle.Text = tags["title"];
            NowArtist.Text = string.Join(" · ", new[] { DisplayArtist(tags["artist"]), tags.GetValueOrDefault("album"),
                tags.GetValueOrDefault("year") ?? tags.GetValueOrDefault("albumYear") }.Where(s => !string.IsNullOrWhiteSpace(s)));
            await Cover(NowArt, tags, token);
        }
        catch (Exception) { }
    }

    private void OnTrackInfo(object sender, MouseButtonEventArgs e)
    {
        if (Current != null) ShowTrackInfo(Current);
    }

    private async void OnKaraoke(object sender, RoutedEventArgs e)
    {
        if (karaoke != null) { karaoke.Activate(); return; }
        var pending = nowDetails;
        if (pending == null) return;
        try
        {
            var data = await pending;
            if (nowDetails != pending || karaoke != null || Current == null) return;
            var key = CloudLibrary.Active.Email + "|" + Current.Path;
            LyricFiles.Load(key, data);
            karaoke = new KaraokeWindow(data["title"], data["artist"],
                data.GetValueOrDefault("syncedLyrics") ?? data.GetValueOrDefault("lyrics") ?? "",
                data.GetValueOrDefault("translation") ?? "", () => player.Position,
                () => player.NaturalDuration.HasTimeSpan ? player.NaturalDuration.TimeSpan : TimeSpan.Zero,
                time => { if (player.NaturalDuration.HasTimeSpan && time <= player.NaturalDuration.TimeSpan) player.Position = time; },
                () => OnPlay(this, new RoutedEventArgs()))
            {
                Owner = this, Album = data.GetValueOrDefault("album") ?? "",
                Seconds = double.TryParse(data.GetValueOrDefault("seconds"), out var length) ? length : 0
            };
            karaoke.Imported += (text, translated) =>
            {
                LyricFiles.Save(key, text, translated);
                LyricFiles.Load(key, data);
            };
            karaoke.Closed += (_, _) => karaoke = null;
            karaoke.Show();
        }
        catch (Exception) { SetStatus("Не удалось открыть караоке."); }
    }

    private void ShowTrackInfo(Song song)
    {
        var cloud = CloudLibrary.Active;
        var window = new Window
        {
            Title = "О треке · Shalala", Owner = this, Width = 620, Height = 535,
            MinHeight = 340, MinWidth = 485, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new LinearGradientBrush(Color.FromRgb(66, 18, 33), Color.FromRgb(17, 12, 16), 70),
            Foreground = Brushes.White, FontFamily = FontFamily, FontSize = 14
        };
        var body = new StackPanel { Margin = new Thickness(25) };
        window.Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 20) };
        body.Children.Add(head);
        var cover = new Border { Width = 144, Height = 144, CornerRadius = new CornerRadius(10), Child = new ArtTile(1) };
        head.Children.Add(cover);
        var captions = new StackPanel { Margin = new Thickness(20, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        head.Children.Add(captions);
        TextBlock Text(string text, double size, string color = "#fff4f5") => new()
        {
            Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Foreground = Brush(color),
            Margin = new Thickness(0, 4, 0, 4)
        };
        var name = Text(song.Title, 23);
        name.FontWeight = FontWeights.SemiBold;
        var artist = Text(song.Artist, 17, "#ff9bb4");
        captions.Children.Add(name); captions.Children.Add(artist);
        var status = Text("Ищем сведения в Shalala…", 14, "#d4b8c2");
        body.Children.Add(status);
        var sound = Text("", 14, "#ffb9cf");
        body.Children.Add(sound);
        SoundStatus? trackSound = null;
        void UpdateSound()
        {
            var profileSound = cloud.GetSoundStatus(song.Path);
            var latest = profileSound is { Pending: false } ? profileSound : trackSound ?? profileSound;
            if (latest?.State is "acoustid" or "local" or "shazam" &&
                cloud.Songs.FirstOrDefault(item => item.Path == song.Path) is { } recognized)
            {
                name.Text = recognized.Title;
                artist.Text = DisplayArtist(recognized.Artist);
            }
            sound.Text = latest?.Describe() ?? "";
            sound.Visibility = sound.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateSound();
        cloud.SoundStatusesChanged += UpdateSound;
        using var lifetime = new CancellationTokenSource();
        window.Closed += (_, _) => { cloud.SoundStatusesChanged -= UpdateSound; lifetime.Cancel(); };
        Button ActionButton(string label, Action click, bool primary = false)
        {
            var b = Chip(label, click, primary);
            b.Style = (Style)FindResource(typeof(Button));
            return b;
        }
        if (cloud.GetSoundStatus(song.Path) is { State: "review" or "verified", Pending: false })
        {
            var edit = ActionButton("Сравнить и исправить", () => { window.Close(); OpenReview(song); }, true);
            edit.HorizontalAlignment = HorizontalAlignment.Left;
            body.Children.Add(edit);
        }
        window.Loaded += async (_, _) =>
        {
            try
            {
                var tags = await (Current?.Path == song.Path && nowDetails != null ? nowDetails : cloud.TrackInfoAsync(song));
                if (!window.IsVisible) return;
                trackSound = SoundStatus.FromTags(tags);
                LyricFiles.Load(cloud.Email + "|" + song.Path, tags);
                name.Text = tags["title"]; artist.Text = DisplayArtist(tags["artist"]);
                UpdateSound();
                _ = Cover(cover, tags, lifetime.Token);
                body.Children.Remove(status);
                foreach (var (key, title) in new[] { ("album","Альбом"), ("year","Год"), ("albumYear","Год альбома"),
                    ("albumArtist","Исполнитель альбома"), ("genre","Жанр"), ("albumGenres","Жанры альбома"), ("artistGenres","Стили артиста"),
                    ("country","Страна артиста"), ("composer","Композитор"), ("disc","Диск"), ("trackNumber","Трек"),
                    ("format","Формат"), ("seconds","Длительность, с") })
                {
                    if (!tags.TryGetValue(key, out var value) || (key == "albumYear" && tags.GetValueOrDefault("year") == value)) continue;
                    var row = new DockPanel();
                    var caption = Text(title, 13, "#d4b8c2");
                    caption.Width = 175;
                    row.Children.Add(caption); row.Children.Add(Text(value, 14));
                    body.Children.Add(row);
                }
                var actions = new WrapPanel { Margin = new Thickness(0, 16, 0, 6) };
                body.Children.Add(actions);
                if (Current?.Path == song.Path)
                    actions.Children.Add(ActionButton("Текст и караоке", () => { window.Close(); OnKaraoke(this, new RoutedEventArgs()); }, true));
                foreach (var (field, kind, label) in new[] { ("artistId", "artists", "Артист"), ("albumId", "albums", "Альбом") })
                    if (long.TryParse(tags.GetValueOrDefault(field), out var id))
                        actions.Children.Add(ActionButton(label, () => { window.Close(); Follow(new(kind, tags[kind == "albums" ? "album" : "artist"], id)); }));
                void Link(string label, string address)
                {
                    actions.Children.Add(ActionButton(label, () =>
                    {
                        try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
                        catch (Exception) { SetStatus("Не удалось открыть браузер."); }
                    }));
                }
                if (long.TryParse(tags.GetValueOrDefault("discogsMaster"), out var master) && master > 0)
                    Link("Discogs ↗", "https://www.discogs.com/master/" + master);
                if (long.TryParse(tags.GetValueOrDefault("appleTrack"), out var songId) && songId > 0)
                    Link("Apple Music ↗", "https://music.apple.com/us/song/" + songId);
                int count = 0;
                foreach (var field in new[] { "video", "clip0", "clip1", "clip2" })
                {
                    if (Uri.TryCreate(tags.GetValueOrDefault(field), UriKind.Absolute, out var url) &&
                        url.Scheme == "https" && url.IsDefaultPort && url.UserInfo == "" &&
                        url.Host is "youtu.be" or "www.youtube.com" or "youtube.com" or "vimeo.com" or "rutube.ru")
                        Link($"Видео {++count} ↗", url.AbsoluteUri);
                }
                if (count == 0) Link("Искать клип ↗", "https://www.youtube.com/results?search_query=" +
                    Uri.EscapeDataString(tags["artist"] + " " + name.Text + " official video"));
                if (tags.ContainsKey("clip0")) body.Children.Add(Text("Ссылки из Discogs по исполнителю и названию", 12, "#d4b8c2"));
                if (tags.ContainsKey("offline")) body.Children.Add(Text("Каталог временно недоступен", 13));
                var lyrics = tags.GetValueOrDefault("syncedLyrics") ?? tags.GetValueOrDefault("lyrics");
                if (!string.IsNullOrEmpty(lyrics)) body.Children.Add(Text(lyrics, 15));
                if (tags.TryGetValue("translation", out var translation)) body.Children.Add(Text(translation, 14, "#ffb9cf"));
            }
            catch (Exception) { status.Text = "Не удалось получить сведения о треке."; }
        };
        window.ShowDialog();
    }
}
