using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using TagLib;

namespace Shalala;

internal static class LocalTags
{
    private const int MaxCoverBytes = 8 * 1024 * 1024;
    private const int MaxLyricsBytes = 256 * 1024;

    private static string Clean(string value)
    {
        var label = Regex.Replace(value.Replace('_', ' ').Trim(), @"\s+", " ");
        return Regex.Replace(label, @"(?:[\s\-–—]+[\[(]?(?:kissvk\.com|skysound\.cc|(?:96|128|160|192|224|256|320)\s*kbps)[\])]?)+$", "", RegexOptions.IgnoreCase).Trim();
    }

    internal static Song Describe(string path, string name, Dictionary<string, string> tags)
    {
        var label = Clean(name);
        var title = tags.GetValueOrDefault("title") ?? "";
        var artist = tags.GetValueOrDefault("artist") ?? "";
        var parts = label.Split([" - ", " — ", " – "], 2, StringSplitOptions.TrimEntries);
        if (parts.Length == 1 && label.Count(c => c == '-') == 1 && Regex.IsMatch(name, @"(kissvk\.com|skysound\.cc)", RegexOptions.IgnoreCase))
            parts = label.Split('-', 2, StringSplitOptions.TrimEntries);
        if (tags.GetValueOrDefault("soundStatus") != "verified" &&
            parts.Length == 2 && parts.All(p => p.Length > 0) && !int.TryParse(parts[0], out _))
        {
            if (artist.Length == 0 && (title.Length == 0 || Clean(title) == label || title == parts[1]))
                artist = parts[0];
            if (artist == parts[0] && (title.Length == 0 || Clean(title) == label)) title = parts[1];
        }
        var year = tags.GetValueOrDefault("year") ?? tags.GetValueOrDefault("albumYear");
        if (year?.Length > 4 && year[4] == '-') year = year[..4];
        return new Song(title.Length > 0 ? title : label, artist, path)
        {
            Album = tags.GetValueOrDefault("album"), AlbumArtist = tags.GetValueOrDefault("albumArtist"), Year = year
        };
    }

    internal static Song RefreshSaved(Song song)
    {
        if (!string.IsNullOrWhiteSpace(song.Artist) && song.Artist != "Shalala") return song;
        var parsed = Describe(song.Path, Path.GetFileNameWithoutExtension(song.Path), new());
        return song with { Artist = parsed.Artist, Title = parsed.Artist.Length > 0 ? parsed.Title : Clean(song.Title) };
    }

    internal static Dictionary<string, string> Read(string path, bool full = true)
    {
        var result = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal) || !System.IO.File.Exists(path))
            return result;

        void Set(string key, string? value, int limit = 4096)
        {
            if (value is not null && value.Length <= limit && !string.IsNullOrWhiteSpace(value))
                result[key] = value.Trim();
        }

        void SetNumber(string key, uint value)
        {
            if (value > 0) result[key] = value.ToString(CultureInfo.InvariantCulture);
        }

        try
        {
            using var file = TagLib.File.Create(path, full ? ReadStyle.Average | ReadStyle.PictureLazy : ReadStyle.PictureLazy);
            var tag = file.Tag;
            Set("title", tag.Title);
            Set("artist", tag.JoinedPerformers);
            Set("album", tag.Album);
            Set("albumArtist", tag.JoinedAlbumArtists);
            SetNumber("year", tag.Year);
            Set("genre", tag.JoinedGenres);
            SetNumber("trackNumber", tag.Track);
            SetNumber("disc", tag.Disc);
            Set("composer", tag.JoinedComposers);

            if (full)
            {
                SetNumber("seconds", (uint)Math.Round(file.Properties.Duration.TotalSeconds));
                Set("format", Path.GetExtension(path).TrimStart('.').ToUpperInvariant());
                var id3 = file.GetTag(TagTypes.Id3v2, false) as TagLib.Id3v2.Tag;
                var xiphTag = file.GetTag(TagTypes.Xiph, false);
                var xiph = xiphTag as TagLib.Ogg.XiphComment
                    ?? (xiphTag as TagLib.Ogg.GroupedComment)?.Comments.FirstOrDefault();
                var apple = file.GetTag(TagTypes.Apple, false) as TagLib.Mpeg4.AppleTag;
                var ape = file.GetTag(TagTypes.Ape, false) as TagLib.Ape.Tag;

                string? CustomField(params string[] names)
                {
                    foreach (var name in names)
                    {
                        var value = xiph?.GetFirstField(name)
                            ?? ape?.GetItem(name)?.ToString()
                            ?? apple?.GetDashBox("com.apple.iTunes", name)
                            ?? (id3 is null ? null : TagLib.Id3v2.UserTextInformationFrame.Get(id3, name, false)?.Text.FirstOrDefault());
                        if (!string.IsNullOrWhiteSpace(value)) return value;
                    }
                    return null;
                }

                var synced = id3?.GetFrames<TagLib.Id3v2.SynchronisedLyricsFrame>()
                    .FirstOrDefault(f => (int)f.Format == 2 && (int)f.Type == 1);
                if (synced?.Text != null)
                    Set("syncedLyrics", string.Join("\n", synced.Text.Take(2000).Select(l =>
                        $"[{l.Time / 60000:00}:{l.Time / 1000 % 60:00}.{l.Time % 1000:000}]{l.Text}")), MaxLyricsBytes);
                Set("lyrics", tag.Lyrics ?? CustomField("LYRICS", "UNSYNCEDLYRICS"), MaxLyricsBytes);
                Set("translation", CustomField("LYRICS_TRANSLATION", "TRANSLATION", "LYRICS_RU"), MaxLyricsBytes);
                Set("video", CustomField("VIDEO", "VIDEO_URL", "YOUTUBE"));
                if (tag.Pictures.FirstOrDefault()?.Data is { Count: > 0 and <= MaxCoverBytes } picture)
                    Set("cover", CoverDataUri(picture.Data), int.MaxValue);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or CorruptFileException or FormatException or OverflowException)
        {
            // Sidecar files can still provide metadata when the audio tags are unreadable.
        }

        if (!result.ContainsKey("artist") || !result.ContainsKey("title"))
        {
            var inferred = Describe(path, Path.GetFileNameWithoutExtension(path), result);
            if (inferred.Artist.Length > 0) result["artist"] = inferred.Artist;
            result["title"] = inferred.Title;
        }
        if (!full) return result;

        Set("lyrics", ReadText(Path.ChangeExtension(path, ".lrc")) ?? ReadText(Path.ChangeExtension(path, ".txt")), MaxLyricsBytes);
        Set("translation", ReadText(Path.ChangeExtension(path, ".ru.lrc")) ?? ReadText(Path.ChangeExtension(path, ".ru.txt")), MaxLyricsBytes);
        if (!result.ContainsKey("cover"))
        {
            var directory = Path.GetDirectoryName(path) ?? "";
            Set("cover", CoverDataUri(ReadBytes(Path.Combine(directory, "cover.jpg"), MaxCoverBytes))
                ?? CoverDataUri(ReadBytes(Path.Combine(directory, "folder.jpg"), MaxCoverBytes)), int.MaxValue);
        }

        return result;
    }

    private static byte[]? ReadBytes(string path, int limit)
    {
        try
        {
            using var stream = System.IO.File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var length = stream.Length;
            if (length <= 0 || length > limit) return null;
            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ReadText(string path)
    {
        var bytes = ReadBytes(path, MaxLyricsBytes);
        if (bytes is null) return null;
        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var reader = new StreamReader(input, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            var value = reader.ReadToEnd();
            return string.IsNullOrWhiteSpace(value) || value.Contains('\0') ? null : value;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static string? CoverDataUri(byte[]? bytes)
    {
        if (bytes is null) return null;
        ReadOnlySpan<byte> data = bytes;
        var mime = data.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }) ? "jpeg"
            : data.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) ? "png"
            : data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8) ? "gif"
            : data.StartsWith("BM"u8) ? "bmp"
            : null;
        return mime is null ? null : $"data:image/{mime};base64,{Convert.ToBase64String(bytes)}";
    }
}
