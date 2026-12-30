using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Shalala;

internal sealed record TrackReview(string Revision, Dictionary<string,string> Current,
    Dictionary<string,string>? Acoustid, Dictionary<string,string>? Shazam, string? Score);

public sealed partial class CloudLibrary
{
    internal async Task SaveReview(Guid audio, string revision, string source, Dictionary<string,string> fields)
    {
        var item = await PostAsync<JsonElement>("review", new { audio, revision, source, fields });
        if (current != this || item.GetProperty("id").GetGuid() != audio) return;
        var path = AudioPath(audio);
        var tags = item.GetProperty("metadata").Deserialize<Dictionary<string,string>>()!;
        var updated = LocalTags.Describe(path, item.GetProperty("name").GetString() ?? "", tags);
        int index = Songs.FindIndex(song => song.Path == path);
        if (index >= 0) Songs[index] = updated;
        foreach (var id in personal.Where(pair => pair.Value.Path == path).Select(pair => pair.Key).ToArray())
            personal[id] = updated;
        soundStatuses[path] = SoundStatus.FromTags(tags)!;
        soundPollAttempts.Remove(path);
        SoundStatusesChanged?.Invoke();
        RecognitionCompleted?.Invoke();
    }
}

public partial class MainWindow
{
    private bool showVerified;

    private static bool InReview(CloudLibrary cloud, Song song) =>
        cloud.GetSoundStatus(song.Path) is { State: "review", Pending: false };

    private void UpdateReviewBadge()
    {
        var cloud = CloudLibrary.Active;
        var count = cloud.Songs.Count(song => InReview(cloud, song));
        ReviewCount.Text = count > 99 ? "99+" : count.ToString();
        ReviewBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderReviews()
    {
        if (!CloudLibrary.Connected)
        {
            var connect = Chip("Войти в Shalala", () => EnsureProfile(), true);
            connect.HorizontalAlignment = HorizontalAlignment.Left;
            TrackRows.Children.Add(connect);
            Note("Войдите, чтобы проверить загрузки из личной фонотеки.");
            return;
        }
        var cloud = CloudLibrary.Active;
        var pending = cloud.Songs.Where(s => InReview(cloud, s)).ToList();
        var done = cloud.Songs.Where(s => cloud.GetSoundStatus(s.Path)?.State == "verified").ToList();
        var tabs = new WrapPanel { Margin = new Thickness(0,0,0,12) };
        TrackRows.Children.Add(tabs);
        void Switch(bool verified) { showVerified = verified; Render(); MainScroll.ScrollToTop(); }
        tabs.Children.Add(Chip($"К проверке · {pending.Count}", () => Switch(false), !showVerified));
        tabs.Children.Add(Chip($"Проверенные · {done.Count}", () => Switch(true), showVerified));
        var refresh = Chip("Обновить", () => { });
        refresh.Click += async (_, _) =>
        {
            refresh.IsEnabled = false;
            try { await cloud.RefreshAsync(); if (cloud == CloudLibrary.Active) { ApplyProfile(); ApplyRecognition(); } }
            catch (SessionExpiredException) { Expire(cloud); }
            catch (Exception) { SetStatus("Не удалось обновить фонотеку."); }
            finally { refresh.IsEnabled = true; }
        };
        tabs.Children.Add(refresh);
        var songs = showVerified ? done : pending;
        if (songs.Count == 0)
        {
            Note(showVerified ? "Здесь появятся треки, которые вы проверили." : "Все спорные записи проверены.");
            return;
        }
        foreach (var song in songs)
        {
            var row = new DockPanel();
            var edit = Chip(showVerified ? "Изменить" : "Сравнить", () => OpenReview(song));
            edit.Margin = new Thickness(10,0,0,0);
            edit.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(edit, Dock.Right);
            row.Children.Add(edit);
            var play = new Button { Content = "▶", FontSize = 16, Foreground = Brush("#ff7390"),
                ToolTip = "Послушать трек", Margin = new Thickness(0,0,10,0), VerticalAlignment = VerticalAlignment.Center };
            play.Click += (_, _) => ReviewPlayback(song);
            row.Children.Add(play);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var title = Label(song.Title, 16); title.FontWeight = FontWeights.SemiBold;
            text.Children.Add(title);
            var details = Label(string.Join("  ·  ", new[] { song.Artist, song.Album, song.Year }
                .Where(x => !string.IsNullOrWhiteSpace(x))), 13, Brush("#e1b9c3"));
            details.Margin = new Thickness(0,3,0,0);
            text.Children.Add(details);
            row.Children.Add(text);
            TrackRows.Children.Add(new Border { Background = Brush("#18ffccd6"), CornerRadius = new CornerRadius(10),
                Padding = new Thickness(7,12,15,12), Margin = new Thickness(0,0,0,7), Child = row });
        }
    }

    private bool ReviewPlayback(Song song)
    {
        if (Current?.Path == song.Path) OnPlay(this, new RoutedEventArgs());
        else
        {
            int index = queue.FindIndex(s => s.Path == song.Path);
            if (index < 0) { index = queue.Count; queue.Add(song); }
            PlaySet(queue, index);
        }
        return playing;
    }

    private async void OpenReview(Song song)
    {
        var cloud = CloudLibrary.Active;
        if (SongKey(song).Audio is not Guid audio || !CloudLibrary.Connected || openingReview) return;
        openingReview = true;
        try
        {
            SetStatus("Загружаю варианты…");
            var review = await cloud.PostAsync<TrackReview>("review", new { audio });
            if (cloud != CloudLibrary.Active || !IsVisible) return;
            SetStatus("");
            var editor = new ReviewWindow(this, song, review, () => ReviewPlayback(song),
                Current?.Path == song.Path && playing,
                (source, fields) => cloud.SaveReview(audio, review.Revision, source, fields));
            if (editor.ShowDialog() == true)
            {
                SetStatus("Сохранено в Shalala");
                if (page == Page.Review) Render();
            }
        }
        catch (SessionExpiredException) { Expire(cloud); }
        catch (ProfileException e) { SetStatus(e.Message); }
        catch (Exception) { SetStatus("Не удалось открыть варианты. Проверьте подключение."); }
        finally { openingReview = false; }
    }
    private bool openingReview;
}
