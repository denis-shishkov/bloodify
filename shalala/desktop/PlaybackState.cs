using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace Shalala;

public partial class MainWindow
{
    private sealed record Playback(Song[] Queue, int Index, TimeSpan Position, TimeSpan Duration);

    private static byte[] PlaybackKey => SHA256.HashData(Encoding.UTF8.GetBytes(
        "Shalala/playback/v1/" + (CloudLibrary.Connected ? CloudLibrary.Active.Email.ToLowerInvariant() : "guest")));

    private static string PlaybackPath(byte[] key) => Path.Combine(
        Path.GetDirectoryName(StatePath)!, "playback", Convert.ToHexString(key) + ".bin");

    private void SavePlayback()
    {
        if (Current == null) return;
        var key = PlaybackKey;
        var path = PlaybackPath(key);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var duration = player.NaturalDuration.HasTimeSpan ? player.NaturalDuration.TimeSpan : TimeSpan.Zero;
            var position = player.Position;
            if (position < TimeSpan.Zero || position >= duration) position = TimeSpan.Zero;
            var state = new Playback(queue.ToArray(), currentIndex, position, duration);
            var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(state), key, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            SetStatus("Не удалось сохранить позицию воспроизведения.");
        }
        finally
        {
            try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private void RestorePlayback()
    {
        if (Current != null && (player.Source != null || playing)) return;
        var key = PlaybackKey;
        var path = PlaybackPath(key);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 32 * 1024 * 1024) return;
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), key, DataProtectionScope.CurrentUser);
            var saved = JsonSerializer.Deserialize<Playback>(bytes);
            if (saved?.Queue == null || saved.Index < 0 || saved.Index >= saved.Queue.Length) return;
            var personal = CloudLibrary.Active.Songs.ToDictionary(s => s.Path);
            var restored = new List<Song>();
            int index = -1;
            for (int i = 0; i < saved.Queue.Length; ++i)
            {
                var song = saved.Queue[i];
                if (song?.Path == null) continue;
                if (IsStream(song.Path))
                {
                    if (personal.TryGetValue(song.Path, out var current)) song = current;
                    else if (!(long.TryParse(song.Path.Split('/')[^1], out var id)
                        && id > 0 && song.Path == CloudLibrary.CatalogPath(id))) continue;
                }
                else if (!Path.IsPathFullyQualified(song.Path) || !AudioExtensions.Contains(Path.GetExtension(song.Path))
                    || (i == saved.Index && !File.Exists(song.Path))) continue;
                else song = LocalTags.RefreshSaved(song);
                if (i == saved.Index) index = restored.Count;
                restored.Add(song);
            }
            if (index < 0) { SetStatus("Последний трек больше недоступен."); return; }
            queue.Clear();
            queue.AddRange(restored);
            history.Clear();
            currentIndex = index;
            playing = false;
            player.Close();
            if (saved.Duration > TimeSpan.Zero && saved.Position >= TimeSpan.Zero && saved.Position < saved.Duration)
                player.Prepare(saved.Position, new Duration(saved.Duration));
            UpdatePlayback();
            if (page == Page.Queue) Render();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException)
        {
            SetStatus("Не удалось восстановить очередь.");
        }
    }
}
