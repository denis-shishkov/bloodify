using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Shalala;

internal sealed record SavedItem(long? Track, Guid? Audio, string Name, string Artist);
internal sealed record Playlist(Guid Id, string Name, SavedItem[] Items, string? Description = null, string? Cover = null);
internal sealed record Lists(Playlist[] Playlists, Guid[] LikedAudio);
internal sealed class SessionExpiredException() : Exception("Сеанс завершён. Войдите снова.");
internal sealed class ProfileException(string message) : Exception(message);

public sealed partial class CloudLibrary
{
    const string Origin = "https://preview.shalala.ru";
    const string SessionName = "shalala_listener";
    static readonly Uri ListenerUri = new(Origin + "/api/v1/listener/");
    static readonly string SessionFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shalala", "session.bin");
    static readonly byte[] Purpose = Encoding.UTF8.GetBytes(Origin);
    readonly CookieContainer cookies = new();
    readonly HttpClient client;
    readonly Dictionary<string, string> paths = new();
    static CloudLibrary? current;
    internal Lists Lists { get; private set; } = new([], []);
    internal string Email { get; private set; } = "";
    internal string DisplayName { get; private set; } = "";
    internal List<Song> Songs { get; } = [];
    internal static bool Remembered => File.Exists(SessionFile);

    public CloudLibrary()
    {
        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = cookies })
        { BaseAddress = new Uri(Origin + "/api/v1/"), MaxResponseContentBufferSize = 64 * 1024 * 1024, Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ShalalaDesktop/2.0");
    }
    internal static string AudioPath(Guid id) => Origin + "/api/v1/listener/listen?id=" + id;
    internal static void Forget() { if (File.Exists(SessionFile)) File.Delete(SessionFile); }
    void Store()
    {
        var value = cookies.GetCookies(ListenerUri)[SessionName]?.Value ?? throw new SessionExpiredException();
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Purpose, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(SessionFile)!);
        string temp = SessionFile + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllBytes(temp, encrypted); File.Move(temp, SessionFile, true); }
        finally { File.Delete(temp); }
    }

    internal async Task RestoreAsync()
    {
        try
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(SessionFile), Purpose, DataProtectionScope.CurrentUser);
            cookies.Add(ListenerUri, new Cookie(SessionName, Encoding.UTF8.GetString(bytes), ListenerUri.AbsolutePath) { Secure = true, HttpOnly = true });
            var state = await client.GetFromJsonAsync<JsonElement>("listener/state");
            await AcceptAsync(state);
        }
        catch (Exception e) when (e is CryptographicException or CookieException or SessionExpiredException)
        {
            Forget(); throw new SessionExpiredException();
        }
    }

    async Task AcceptAsync(JsonElement state)
    {
        var user = state.GetProperty("user");
        if (user.ValueKind != JsonValueKind.Object) throw new SessionExpiredException();
        csrf = state.GetProperty("csrf").GetString();
        Email = user.GetProperty("email").GetString() ?? "";
        var name = user.GetProperty("name").GetString();
        DisplayName = string.IsNullOrWhiteSpace(name) ? Email : name;
        await RefreshAsync();
    }

    internal string? AccountMessage { get; private set; }

    internal async Task<bool> AuthenticateAsync(string action, object fields, bool remember)
    {
        if (csrf == null) csrf = (await client.GetFromJsonAsync<JsonElement>("listener/state")).GetProperty("csrf").GetString();
        var state = await PostAsync<JsonElement>(action, fields);
        csrf = state.GetProperty("csrf").GetString();
        AccountMessage = state.TryGetProperty("message", out var message) ? message.GetString() : null;
        if (state.GetProperty("user").ValueKind != JsonValueKind.Object) return false;
        try
        {
            await AcceptAsync(state);
            if (remember) Store(); else Forget();
            return true;
        }
        catch
        {
            try { await PostAsync<JsonElement>("logout", new { }); } catch (HttpRequestException) { }
            throw;
        }
    }

    internal async Task<T> PostAsync<T>(string action, object values)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "listener/" + action);
        request.Headers.Add("Origin", Origin);
        request.Headers.Add("X-CSRFToken", csrf);
        request.Content = JsonContent.Create(values);
        await request.Content.LoadIntoBufferAsync();
        using var response = await client.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.Unauthorized && action != "login") throw new SessionExpiredException();
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadFromJsonAsync<JsonElement>();
            throw new ProfileException(error.TryGetProperty("error", out var msg) ? msg.GetString() ?? "Ошибка профиля" : "Проверьте данные профиля.");
        }
        return await response.Content.ReadFromJsonAsync<T>() ?? throw new InvalidDataException();
    }

    internal async Task RefreshAsync()
    {
        var data = await client.GetFromJsonAsync<JsonElement>("listener/music");
        if (!data.GetProperty("signedIn").GetBoolean()) throw new SessionExpiredException();
        await LoadProfile(CancellationToken.None);
        await ReadListsAsync();
        Songs.Clear(); personal.Clear();
        var recognition = new Dictionary<string, SoundStatus>();
        foreach (var item in data.GetProperty("items").EnumerateArray())
        {
            var id = item.GetProperty("id").GetGuid();
            var catalog = item.GetProperty("source").GetString() == "catalog";
            var target = catalog ? "audio/" + item.GetProperty("track").GetInt64() : "listener/listen?id=" + id;
            var label = item.GetProperty("name").GetString() ?? "Трек";
            var key = AudioPath(id);
            paths[key] = target;
            var tags = item.TryGetProperty("metadata", out var meta) ? meta.Deserialize<Dictionary<string, string>>() : null;
            if (SoundStatus.FromTags(tags) is { } sound) recognition[key] = sound;
            Songs.Add(LocalTags.Describe(key, label, tags ?? new()));
            if (item.GetProperty("track") is { ValueKind: JsonValueKind.Number } track)
                personal.TryAdd(track.GetInt64(), Songs[^1]);
        }
        SetSoundStatuses(recognition);
    }

    internal async Task<Song> ResolveFileAsync(string file)
    {
        await using var stream = File.OpenRead(file);
        if (stream.Length is <= 0 or > 67108864) throw new ProfileException("Выберите непустой аудиофайл до 64 МБ.");
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
        var match = await PostAsync<JsonElement>("match-audio", new { digest });
        if (match.TryGetProperty("track", out var track))
        {
            var id = track.GetInt64();
            var path = CatalogPath(id);
            paths[path] = "audio/" + id;
            var local = await Task.Run(() => LocalTags.Read(file, false));
            return LocalTags.Describe(path, Path.GetFileNameWithoutExtension(file), local);
        }
        Guid audio;
        if (match.TryGetProperty("audio", out var own))
        {
            audio = own.GetGuid();
            if (!Songs.Any(s => s.Path == AudioPath(audio))) await RefreshAsync();
        }
        else audio = await UploadAsync(file);
        return Songs.First(s => s.Path == AudioPath(audio));
    }

    internal async Task<Guid> UploadAsync(string file)
    {
        await using var stream = File.OpenRead(file);
        if (stream.Length is <= 0 or > 67108864) throw new ProfileException("Выберите непустой аудиофайл до 64 МБ.");
        using var request = new HttpRequestMessage(HttpMethod.Post, "listener/upload");
        request.Headers.Add("Origin", Origin);
        request.Headers.Add("X-CSRFToken", csrf);
        request.Headers.Add("X-Audio-Name", Uri.EscapeDataString(Path.GetFileNameWithoutExtension(file)));
        request.Content = new StreamContent(stream);
        request.Content.Headers.ContentLength = stream.Length;
        request.Content.Headers.ContentType = new("application/octet-stream");
        using var response = await client.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new SessionExpiredException();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (!response.IsSuccessStatusCode) throw new ProfileException(result.GetProperty("error").GetString() ?? "Ошибка загрузки");
        await RefreshAsync();
        return result.GetProperty("id").GetGuid();
    }

    internal async Task ReadListsAsync()
    {
        using var res = await client.GetAsync("listener/playlists");
        if (res.StatusCode == HttpStatusCode.Unauthorized) throw new SessionExpiredException();
        res.EnsureSuccessStatusCode();
        Lists = await res.Content.ReadFromJsonAsync<Lists>() ?? throw new InvalidDataException();
    }
    internal async Task ChangeAsync(object values) => Lists = await PostAsync<Lists>("playlist", values);
    internal void Use() { current?.Stop(); current = this; StartSoundPolling(); }
    internal void Stop() { StopSoundPolling(); client.Dispose(); }
    internal static async Task LogoutAsync()
    {
        var session = current;
        current = null;
        session?.StopSoundPolling();
        try
        {
            Forget();
            if (session != null) await session.PostAsync<JsonElement>("logout", new { });
        }
        finally { session?.Stop(); }
    }
    internal static async Task<Stream> OpenAsync(Uri uri, CancellationToken token)
    {
        var session = Active;
        if (!session.paths.TryGetValue(uri.AbsoluteUri, out var path) && !guest.paths.TryGetValue(uri.AbsoluteUri, out path))
        {
            if (!long.TryParse(uri.Segments.Last(), out var id) || id <= 0 || uri.AbsoluteUri != CatalogPath(id))
                throw new InvalidOperationException("Подключите фонотеку заново.");
            var allowed = await session.client.GetFromJsonAsync<Availability>("audio/availability?ids=" + id, token);
            if (allowed?.Ids.Contains(id) != true) throw new InvalidOperationException("Запись недоступна.");
            path = "audio/" + id;
        }
        var bytes = await session.client.GetByteArrayAsync(path, token);
        return new MemoryStream(bytes, writable: false);
    }
}
