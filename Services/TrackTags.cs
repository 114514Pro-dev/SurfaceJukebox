using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SurfaceJukebox.Models;

namespace SurfaceJukebox.Services;

/// <summary>
/// Turns a track's tags and sidecar text into a <see cref="TrackInfo"/>: the artist, a credit line and LRC lyrics.
/// Pure text handling, so it is unit-tested without ffmpeg.
/// </summary>
internal static class TrackTags
{
    private const int MaxLineLength = 120;
    private const int MaxCreditLength = 160;

    private static readonly Regex Stamp = new(@"\[(\d{1,3}):(\d{1,2}(?:[.:]\d{1,3})?)\]", RegexOptions.Compiled);
    private static readonly Regex Offset = new(@"^\s*\[offset:\s*([+-]?\d+)\s*\]", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);
    private static readonly Regex Translated = new(@"^(.*?)\s*[（(]\s*翻译\s*[：:]\s*(.*?)\s*[)）]\s*$", RegexOptions.Compiled);

    /// <summary>
    /// Builds the info from lower-cased tag keys. A sidecar <c>.lrc</c> replaces embedded lyrics and a sidecar
    /// credit replaces the licence tags.
    /// </summary>
    public static TrackInfo Compose(IReadOnlyDictionary<string, string> tags, string? sidecarLyrics, string? sidecarCredit)
    {
        string artist = Clean(First(tags, "artist", "album_artist", "albumartist", "composer"), MaxCreditLength);
        string credit = !string.IsNullOrWhiteSpace(sidecarCredit)
            ? Clean(string.Join(" · ", sidecarCredit!.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)), MaxCreditLength)
            : Clean(First(tags, "license", "licence", "copyright"), MaxCreditLength);

        string lyricsText = !string.IsNullOrWhiteSpace(sidecarLyrics) ? sidecarLyrics! : FindTimedLyrics(tags);
        return new TrackInfo(artist, credit, ParseLrc(lyricsText));
    }

    /// <summary>
    /// Reads ffmpeg's <c>-f ffmetadata</c> dump: <c>key=value</c> lines until the first section, where a backslash
    /// escapes the next character and a trailing backslash continues the value on the next line. Keys are lower-cased.
    /// </summary>
    public static Dictionary<string, string> ParseFfmetadata(string? text)
    {
        Dictionary<string, string> tags = new(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text))
        {
            return tags;
        }

        string[] lines = text!.Replace("\r\n", "\n").Split('\n');
        System.Text.StringBuilder entry = new();
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (entry.Length == 0)
            {
                if (line.StartsWith("[", StringComparison.Ordinal))
                {
                    break;
                }

                if (line.Length == 0 || line[0] == ';' || line[0] == '#')
                {
                    continue;
                }
            }

            entry.Append(line);
            if (EndsWithOddBackslashes(line) && i + 1 < lines.Length)
            {
                entry.Length--;
                entry.Append('\n');
                continue;
            }

            AddEntry(entry.ToString(), tags);
            entry.Clear();
        }

        if (entry.Length > 0)
        {
            AddEntry(entry.ToString(), tags);
        }

        return tags;
    }

    private static bool EndsWithOddBackslashes(string line)
    {
        int count = 0;
        for (int i = line.Length - 1; i >= 0 && line[i] == '\\'; i--)
        {
            count++;
        }

        return count % 2 == 1;
    }

    private static void AddEntry(string entry, Dictionary<string, string> tags)
    {
        System.Text.StringBuilder key = new();
        System.Text.StringBuilder value = new();
        System.Text.StringBuilder target = key;
        for (int i = 0; i < entry.Length; i++)
        {
            char c = entry[i];
            if (c == '\\' && i + 1 < entry.Length)
            {
                target.Append(entry[++i]);
            }
            else if (c == '=' && target == key)
            {
                target = value;
            }
            else
            {
                target.Append(c);
            }
        }

        string name = key.ToString().Trim().ToLowerInvariant();
        if (target == value && name.Length > 0 && !tags.ContainsKey(name))
        {
            tags[name] = value.ToString();
        }
    }

    /// <summary>The first lyrics tag with LRC timestamps (FLAC/Vorbis <c>LYRICS</c>, ID3 <c>lyrics-eng</c>, …).</summary>
    public static string FindTimedLyrics(IReadOnlyDictionary<string, string> tags)
    {
        foreach (KeyValuePair<string, string> pair in tags)
        {
            if ((pair.Key.StartsWith("lyrics", StringComparison.Ordinal) || pair.Key.Contains("syncedlyrics"))
                && Stamp.IsMatch(pair.Value))
            {
                return pair.Value;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Parses LRC: one or more <c>[mm:ss.xx]</c> stamps per line, an optional <c>[offset:ms]</c>, and translations
    /// either inline (「原文 (翻译：译文)」) or as a second line with the same stamp. Untimed lines are ignored.
    /// </summary>
    public static IReadOnlyList<LyricLine> ParseLrc(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<LyricLine>();
        }

        float offset = 0f;
        Match offsetMatch = Offset.Match(text);
        if (offsetMatch.Success && int.TryParse(offsetMatch.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int ms))
        {
            offset = ms / 1000f;
        }

        List<(float Seconds, int Order, string Text)> raw = new();
        int order = 0;
        foreach (string rawLine in text!.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            MatchCollection stamps = Stamp.Matches(rawLine);
            if (stamps.Count == 0)
            {
                continue;
            }

            Match last = stamps[stamps.Count - 1];
            string body = rawLine.Substring(last.Index + last.Length).Trim();
            foreach (Match stamp in stamps)
            {
                if (TryParseStamp(stamp, out float seconds))
                {
                    raw.Add((Math.Max(0f, seconds - offset), order++, body));
                }
            }
        }

        raw.Sort((a, b) => a.Seconds != b.Seconds ? a.Seconds.CompareTo(b.Seconds) : a.Order.CompareTo(b.Order));
        List<LyricLine> lines = new(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            (string main, string translation) = SplitTranslation(raw[i].Text);

            // The same stamp twice: the second line is the translation of the first.
            if (translation.Length == 0 && i + 1 < raw.Count && Math.Abs(raw[i + 1].Seconds - raw[i].Seconds) < 0.001f && raw[i + 1].Text.Length > 0 && main.Length > 0)
            {
                translation = raw[i + 1].Text;
                i++;
            }

            lines.Add(new LyricLine(raw[i].Seconds, Clean(main, MaxLineLength), Clean(translation, MaxLineLength)));
        }

        return lines;
    }

    public static TrackInfo OnlineLyrics(string? original, string? translated)
    {
        var lines = ParseLrc(original);
        if (lines.Count == 0) return TrackInfo.Empty;
        var translations = new Dictionary<float, string>();
        foreach (var line in ParseLrc(translated))
            if (line.Text.Length > 0) translations[line.Seconds] = line.Text;
        var merged = new List<LyricLine>(lines.Count);
        foreach (var line in lines)
        {
            if (line.Text.Length > 0 && line.Translation.Length == 0 &&
                translations.TryGetValue(line.Seconds, out string translation) && translation != line.Text)
                merged.Add(new LyricLine(line.Seconds, line.Text, translation));
            else
                merged.Add(line);
        }
        return new TrackInfo(string.Empty, string.Empty, merged);
    }

    private static bool TryParseStamp(Match stamp, out float seconds)
    {
        seconds = 0f;
        if (!int.TryParse(stamp.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes))
        {
            return false;
        }

        string rest = stamp.Groups[2].Value.Replace(':', '.');
        if (!float.TryParse(rest, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out float secs))
        {
            return false;
        }

        seconds = minutes * 60f + secs;
        return true;
    }

    private static (string Main, string Translation) SplitTranslation(string text)
    {
        Match match = Translated.Match(text);
        return match.Success ? (match.Groups[1].Value.Trim(), match.Groups[2].Value.Trim()) : (text, string.Empty);
    }

    private static string First(IReadOnlyDictionary<string, string> tags, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (tags.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    /// <summary>One line, no rich text, capped.</summary>
    private static string Clean(string? value, int max)
    {
        string text = (value ?? string.Empty)
            .Replace('<', '‹')
            .Replace('>', '›')
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Trim();
        return text.Length > max ? text.Substring(0, max - 1) + "…" : text;
    }
}
