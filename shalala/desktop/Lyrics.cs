using System.Globalization;
using System.Text.RegularExpressions;

namespace Shalala;

internal sealed record LyricLine(double Seconds, string Text, string Translation = "");

internal sealed class Lyrics
{
    private static readonly Regex Timestamp = new(@"\[(\d+):([0-5]?\d)(?:[.:](\d{1,3}))?\]");
    private static readonly Regex Offset = new(@"\[offset\s*:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase);
    private static readonly Regex Metadata = new(@"^\s*\[[a-z][a-z0-9_-]*\s*:[^\]]*\]\s*$", RegexOptions.IgnoreCase);
    private readonly List<LyricLine> timed = [];
    private readonly List<string> plain = [];

    public bool IsTimed => timed.Count > 0;
    public bool IsEmpty => !IsTimed && plain.Count == 0;

    public Lyrics(string source)
    {
        var offsetTag = Offset.Match(source);
        double offset = offsetTag.Success && int.TryParse(offsetTag.Groups[1].Value, out var milliseconds)
            ? milliseconds / 1000d
            : 0;

        foreach (var raw in source.Split('\n'))
        {
            if (timed.Count + plain.Count >= 2000) break;
            var line = raw.Trim().TrimStart('\ufeff').TrimStart();
            if (line.Length == 0 || Metadata.IsMatch(line)) continue;

            var tags = Timestamp.Matches(line);
            if (tags.Count == 0)
            {
                plain.Add(line);
                continue;
            }

            var words = Timestamp.Replace(line, "").Trim();
            foreach (Match tag in tags)
            {
                if (timed.Count >= 2000) break;
                if (!int.TryParse(tag.Groups[1].Value, out var minutes) || minutes > 1440) continue;
                var seconds = int.Parse(tag.Groups[2].Value, CultureInfo.InvariantCulture);
                var fraction = tag.Groups[3].Success
                    ? double.Parse("0." + tag.Groups[3].Value, CultureInfo.InvariantCulture)
                    : 0;
                timed.Add(new LyricLine(Math.Max(0, minutes * 60d + seconds + fraction + offset), words));
            }
        }

        if (IsTimed)
        {
            var ordered = timed.OrderBy(line => line.Seconds).ToArray();
            timed.Clear();
            timed.AddRange(ordered);
        }
    }

    private IReadOnlyList<LyricLine> AtDuration(TimeSpan duration)
    {
        if (IsTimed) return timed;
        var step = duration.TotalSeconds > 0 ? duration.TotalSeconds / Math.Max(1, plain.Count) : 0;
        return plain.Select((line, index) => new LyricLine(step * index, line)).ToArray();
    }

    public IReadOnlyList<LyricLine> WithTranslation(Lyrics translation, TimeSpan duration)
    {
        var lines = AtDuration(duration);
        var translated = translation.AtDuration(duration);
        if (translated.Count == 0) return lines;

        if (IsTimed && translation.IsTimed)
        {
            var index = 0;
            return lines.Select(line =>
            {
                while (index + 1 < translated.Count &&
                       Math.Abs(translated[index + 1].Seconds - line.Seconds) <
                       Math.Abs(translated[index].Seconds - line.Seconds))
                    index++;
                return line with
                {
                    Translation = Math.Abs(translated[index].Seconds - line.Seconds) <= 0.75
                        ? translated[index].Text
                        : ""
                };
            }).ToArray();
        }

        var translationIndex = 0;
        return lines.Select(line => line.Text.Length == 0 || translationIndex >= translated.Count
            ? line
            : line with { Translation = translated[translationIndex++].Text }).ToArray();
    }
}
