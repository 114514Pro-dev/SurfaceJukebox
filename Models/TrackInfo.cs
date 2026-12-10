using System;
using System.Collections.Generic;

namespace SurfaceJukebox.Models;

/// <summary>One timed lyric line; an empty <see cref="Text"/> clears the lyrics until the next line.</summary>
internal sealed class LyricLine
{
    public LyricLine(float seconds, string text, string translation)
    {
        Seconds = seconds;
        Text = text;
        Translation = translation;
    }

    public float Seconds { get; }

    public string Text { get; }

    /// <summary>A translation given on the same line (「原文 (翻译：译文)」), or empty.</summary>
    public string Translation { get; }

    public bool IsBlank => Text.Length == 0 && Translation.Length == 0;
}

/// <summary>What a track's tags and sidecar files say about it: who made it, its credit line and timed lyrics.</summary>
internal sealed class TrackInfo
{
    public static TrackInfo Empty { get; } = new(string.Empty, string.Empty, Array.Empty<LyricLine>());

    private readonly int[] _boardLines;

    public TrackInfo(string artist, string credit, IReadOnlyList<LyricLine> lyrics)
    {
        Artist = artist;
        Credit = credit;
        Lyrics = lyrics;
        var boardLines = new List<int>();
        for (int i = 0; i < lyrics.Count; i++)
            if (!lyrics[i].IsBlank) boardLines.Add(i);
        _boardLines = boardLines.ToArray();
    }

    public string Artist { get; }

    /// <summary>Attribution or licence text to show with the title (for example a CC BY credit), or empty.</summary>
    public string Credit { get; }

    /// <summary>Timed lines in order.</summary>
    public IReadOnlyList<LyricLine> Lyrics { get; }

    /// <summary>Preview the first lyric during the intro and hold the last sung line through rests.</summary>
    public int BoardLineAt(float seconds)
    {
        if (_boardLines.Length == 0) return -1;
        int slot = Array.BinarySearch(_boardLines, LineAt(seconds));
        return _boardLines[slot >= 0 ? slot : Math.Max(0, ~slot - 1)];
    }

    /// <summary>The line sung at <paramref name="seconds"/>, or -1 before the first line.</summary>
    public int LineAt(float seconds)
    {
        int low = 0;
        int high = Lyrics.Count - 1;
        int found = -1;
        while (low <= high)
        {
            int mid = (low + high) / 2;
            if (Lyrics[mid].Seconds <= seconds)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return found;
    }
}
