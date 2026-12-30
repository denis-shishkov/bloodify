using System.Net.Http;
using System.Net.Http.Json;
using System.Text;

namespace Shalala;

internal static class OnlineLyrics
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    internal record Entry(string? TrackName, string? ArtistName, string? AlbumName, double Duration,
        string? PlainLyrics, string? SyncedLyrics, bool Instrumental);

    internal static string Key(string value) =>
        string.Concat(value.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToLowerInvariant();

    internal static async Task<string?> Find(string artist, string title, string album, double seconds, CancellationToken token)
    {
        if (artist.Length > 240 || title.Length > 240 || Key(artist) == "" || Key(title) == "") return null;
        var endpoint = "https://lrclib.net/api/search?artist_name=" + Uri.EscapeDataString(artist) +
            "&track_name=" + Uri.EscapeDataString(title);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        var version = typeof(OnlineLyrics).Assembly.GetName().Version!.ToString(3);
        request.Headers.UserAgent.ParseAdd($"Shalala/{version} (https://preview.shalala.ru/player)");
        using var response = await Client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var entries = await response.Content.ReadFromJsonAsync<Entry[]>(token);
        return Choose(entries ?? [], artist, title, album, seconds);
    }

    internal static string? Choose(Entry[] entries, string artist, string title, string album, double seconds)
    {
        var matches = entries.Where(x => x != null && !x.Instrumental &&
            Key(x.ArtistName ?? "") == Key(artist) && Key(x.TrackName ?? "") == Key(title) &&
            (seconds <= 0 || Math.Abs(x.Duration - seconds) <= 2.5))
            .OrderByDescending(x => album.Length > 0 && Key(x.AlbumName ?? "") == Key(album))
            .ThenBy(x => Math.Abs(x.Duration - seconds)).ToList();
        if (seconds <= 0 && matches.Count > 1)
        {
            matches = matches.Where(x => album.Length > 0 && Key(x.AlbumName ?? "") == Key(album)).ToList();
            if (matches.Count != 1) return null;
        }
        foreach (var x in matches)
        {
            if (x.SyncedLyrics is not { Length: > 0 and <= 131072 } lrc) continue;
            var parsed = new Lyrics(lrc);
            if (!parsed.IsTimed) continue;
            var lines = parsed.WithTranslation(new Lyrics(""), TimeSpan.Zero);
            if (lines.Any(l => l.Text.Length > 0) && (seconds <= 0 || lines[^1].Seconds <= seconds + 3))
                return lrc;
        }
        return matches.Select(x => x.PlainLyrics).FirstOrDefault(s =>
            s is { Length: > 0 and <= 131072 } && !string.IsNullOrWhiteSpace(s));
    }
}
