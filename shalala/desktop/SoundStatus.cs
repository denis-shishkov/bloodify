using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace Shalala;

internal sealed record SoundStatus(string State, int? Score, string? Artist, string? Title,
    string? Shazam, string? AcoustArtist, string? AcoustTitle)
{
    internal bool Pending => State == "pending" || Shazam == "pending";

    internal static SoundStatus? FromTags(Dictionary<string, string>? tags)
    {
        if (tags == null || !tags.TryGetValue("soundStatus", out var state)) return null;
        int? score = int.TryParse(tags.GetValueOrDefault("soundScore"), out var value) && value is >= 0 and <= 100
            ? value : null;
        return new(state, score, tags.GetValueOrDefault("soundArtist"), tags.GetValueOrDefault("soundTitle"),
            tags.GetValueOrDefault("shazamStatus"), tags.GetValueOrDefault("acoustidArtist"), tags.GetValueOrDefault("acoustidTitle"));
    }

    internal string? Describe()
    {
        if (Shazam == "pending") return "Повторяем поиск в Shazam…";
        var description = State switch
        {
            "pending" => "Ищем совпадение по звуку. Это может занять несколько минут.",
            "local" => "Совпадение по звуку найдено в Shalala.",
            "acoustid" => "Совпадение по звуку найдено в AcoustID.",
            "shazam" => "Запись распознана в Shazam.",
            "verified" => "Вы проверили данные этого трека.",
            "unknown" when Shazam == "unavailable" => "В AcoustID совпадений нет. Shazam временно недоступен.",
            "unknown" => "Совпадений по звуку не найдено.",
            "review" => "Возможное совпадение по звуку требует проверки.",
            "unavailable" => "Распознавание по звуку недоступно.",
            "insufficient" => "Недостаточно аудиоданных для распознавания.",
            "indexed" => "Звуковой отпечаток добавлен в поиск Shalala.",
            _ => null
        };
        if (State == "review")
        {
            var candidate = string.Join(" — ", new[] { Artist, Title }.Where(part => !string.IsNullOrWhiteSpace(part)));
            if (candidate.Length > 0) description += "\n" + (Shazam == "matched" ? "Shazam · " : "AcoustID · ") + candidate;
            if (!string.IsNullOrEmpty(AcoustTitle) && (AcoustTitle != Title || AcoustArtist != Artist))
                description += $"\nAcoustID · {AcoustArtist} — {AcoustTitle}";
            if (Shazam == "unavailable") description += "\nShazam временно недоступен.";
        }
        if (State is "local" or "acoustid" or "review" && Score is int confidence)
            description += $"\nОценка совпадения: {confidence}%";
        return description;
    }
}

public sealed partial class CloudLibrary
{
    private const int SoundPollAttempts = 60;
    private Dictionary<string, SoundStatus> soundStatuses = new();
    private readonly Dictionary<string, int> soundPollAttempts = new();
    private CancellationTokenSource? soundPolling;
    internal event Action? SoundStatusesChanged;
    internal event Action? RecognitionCompleted;

    internal SoundStatus? GetSoundStatus(string path) => soundStatuses.GetValueOrDefault(path);

    private void SetSoundStatuses(Dictionary<string, SoundStatus> statuses)
    {
        foreach (var (path, status) in statuses)
        {
            if (!status.Pending) continue;
            if (soundStatuses.TryGetValue(path, out var previous))
            {
                if (!previous.Pending) statuses[path] = previous;
                continue;
            }
            soundPollAttempts[path] = SoundPollAttempts;
        }
        foreach (var path in soundPollAttempts.Keys.ToArray())
            if (statuses.GetValueOrDefault(path)?.Pending != true) soundPollAttempts.Remove(path);
        soundStatuses = statuses;
        SoundStatusesChanged?.Invoke();
        StartSoundPolling();
    }

    private void StartSoundPolling()
    {
        if (current != this || soundPolling != null || !soundPollAttempts.Values.Any(count => count > 0)) return;
        soundPolling = new CancellationTokenSource();
        _ = PollSoundStatusesAsync(soundPolling);
    }

    internal void StopSoundPolling() => soundPolling?.Cancel();

    private async Task PollSoundStatusesAsync(CancellationTokenSource polling)
    {
        var token = polling.Token;
        try
        {
            while (current == this && soundPollAttempts.Values.Any(count => count > 0))
            {
                var recent = soundPollAttempts.Values.Any(count => count > SoundPollAttempts - 12);
                await Task.Delay(TimeSpan.FromSeconds(recent ? 5 : 20), token);
                var pending = soundPollAttempts.Where(item => item.Value > 0).Select(item => item.Key).ToHashSet();
                if (pending.Count == 0) return;
                foreach (var path in pending) soundPollAttempts[path]--;

                try
                {
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
                    request.CancelAfter(TimeSpan.FromSeconds(10));
                    var data = await client.GetFromJsonAsync<JsonElement>("listener/music", request.Token);
                    if (token.IsCancellationRequested || current != this || !data.GetProperty("signedIn").GetBoolean()) return;
                    var changed = false;
                    foreach (var item in data.GetProperty("items").EnumerateArray())
                    {
                        var path = AudioPath(item.GetProperty("id").GetGuid());
                        if (!pending.Contains(path) || GetSoundStatus(path)?.Pending != true ||
                            !item.TryGetProperty("metadata", out var metadata)) continue;
                        var tags = metadata.Deserialize<Dictionary<string, string>>();
                        var sound = SoundStatus.FromTags(tags);
                        if (sound is not { Pending: false }) continue;
                        int index = Songs.FindIndex(song => song.Path == path);
                        if (index >= 0 && sound.State is "local" or "acoustid" or "shazam")
                        {
                            Songs[index] = LocalTags.Describe(path, item.GetProperty("name").GetString() ?? Songs[index].Title, tags!);
                            foreach (var id in personal.Where(pair => pair.Value.Path == path).Select(pair => pair.Key).ToArray())
                                personal[id] = Songs[index];
                        }
                        soundStatuses[path] = sound;
                        soundPollAttempts.Remove(path);
                        changed = true;
                    }
                    if (changed)
                    {
                        RecognitionCompleted?.Invoke();
                        SoundStatusesChanged?.Invoke();
                    }
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    return;
                }
                catch (Exception error) when (error is HttpRequestException or JsonException or KeyNotFoundException or FormatException or InvalidOperationException ||
                    error is OperationCanceledException && !token.IsCancellationRequested)
                {
                    // Retry transient failures within the same attempt limit.
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            soundPolling = null;
            polling.Dispose();
        }
    }
}
