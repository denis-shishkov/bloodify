using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Shalala;

internal sealed record Entry(long Id, string Name, int? Year = null, string? Country = null, Entry[]? Artists = null)
{
    public string Credit => string.Join(", ", (Artists ?? []).Select(a => a.Name));
    public string? Reason { get; init; }
}

internal sealed class CatalogData
{
    public string? Name { get; init; }
    public Entry[] Artists { get; init; } = [];
    public Entry[] Albums { get; init; } = [];
    public Entry[] Tracks { get; set; } = [];
    public Entry[] Similar { get; init; } = [];
    public Entry[] Tags { get; init; } = [];
    public string[] Letters { get; init; } = [];
    public bool More { get; init; }
    public bool MoreAlbums { get; init; }
}
internal sealed record Favorite(string Kind, [property: JsonPropertyName("catalog_id")] long Id, Entry? Item);
internal sealed record Pick(Entry Item, string Reason);
internal sealed record Profile(Favorite[] Favorites, Dictionary<string, Pick[]>? Picks, Entry[]? Suggestions, bool Offline);
internal sealed record Account(Profile? User, string Csrf);
internal sealed record Availability(long[] Ids);

public sealed partial class CloudLibrary
{
    internal static string CatalogPath(long id) => Origin + "/api/v1/audio/" + id;
    static readonly CloudLibrary guest = new();
    internal static CloudLibrary Active => current ?? guest;
    internal static bool Connected => current != null;
    internal Profile? Listener { get; private set; }
    private string? csrf;
    private readonly Dictionary<long, Song> personal = new();

    internal async Task LoadProfile(CancellationToken token)
    {
        var state = await client.GetFromJsonAsync<Account>("listener/picks", token);
        token.ThrowIfCancellationRequested();
        Listener = state?.User ?? throw new InvalidOperationException("Подключите профиль заново.");
        csrf = state.Csrf;
    }

    internal async Task FavoriteAsync(string kind, long id, bool liked)
    {
        if (csrf == null) await LoadProfile(CancellationToken.None);
        using var request = new HttpRequestMessage(HttpMethod.Post, "listener/favorite");
        request.Headers.Add("Origin", Origin);
        request.Headers.Add("X-CSRFToken", csrf);
        request.Content = JsonContent.Create(new { kind, catalog_id = id, liked });
        // The gateway requires a known request size.
        await request.Content.LoadIntoBufferAsync();
        using var response = await client.SendAsync(request);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Не удалось обновить избранное профиля.");
        await LoadProfile(CancellationToken.None);
    }

    internal async Task<CatalogData> CatalogAsync(string query, CancellationToken token)
    {
        var data = await client.GetFromJsonAsync<CatalogData>("/player/catalog?" + query, token);
        return data ?? throw new InvalidDataException("Пустой ответ каталога.");
    }

    internal async Task<Dictionary<long, Song>> ResolveAsync(Entry[] tracks, CancellationToken token)
    {
        var result = new Dictionary<long, Song>();
        foreach (var group in tracks.DistinctBy(t => t.Id).Chunk(80))
        {
            var ids = group.Where(t => !personal.ContainsKey(t.Id)).Select(t => t.Id).ToArray();
            var allowed = ids.Length == 0 ? null : await client.GetFromJsonAsync<Availability>("audio/availability?ids=" + string.Join(",", ids), token);
            foreach (var t in group)
            {
                if (personal.TryGetValue(t.Id, out var own)) result[t.Id] = own;
                else if (allowed?.Ids.Contains(t.Id) == true)
                {
                    var key = CatalogPath(t.Id);
                    paths[key] = "audio/" + t.Id;
                    result[t.Id] = new Song(t.Name, t.Credit, key);
                }
            }
        }
        return result;
    }
}
