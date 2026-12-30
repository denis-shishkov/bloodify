using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Shalala;

internal static class LyricFiles
{
    private static string Cache(string key)
    {
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shalala", "lyrics", name + ".json");
    }

    internal static void Load(string key, Dictionary<string, string> tags)
    {
        try
        {
            var path = Cache(key);
            if (!File.Exists(path) || new FileInfo(path).Length > 4_000_000) return;
            var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            if (saved == null) return;
            if (saved.TryGetValue("lyrics", out var lyrics))
            {
                tags.Remove("syncedLyrics");
                tags.Remove("translation");
                tags["lyrics"] = lyrics;
            }
            if (saved.TryGetValue("translation", out var translation)) tags["translation"] = translation;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    internal static void Save(string key, string text, bool translated)
    {
        var path = Cache(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var saved = new Dictionary<string, string>();
        if (translated) Load(key, saved);
        saved[translated ? "translation" : "lyrics"] = text;
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(temporary, JsonSerializer.Serialize(saved));
        File.Move(temporary, path, true);
    }
}
