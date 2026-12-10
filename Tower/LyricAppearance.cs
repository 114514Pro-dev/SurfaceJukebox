using System;
using System.Text.Json.Serialization;

namespace SurfaceJukebox.Tower;

public sealed class LyricAppearance
{
    public bool BoardEnabled { get; set; } = true;
    public int ContextLines { get; set; } = 2;
    public string BoardOriginal { get; set; } = "FFFFFF";
    public string BoardTranslation { get; set; } = "CCFFE5";
    public string BoardContext { get; set; } = "BBC4D2";

    [JsonIgnore]
    public int Revision { get; private set; }

    internal void Changed() => Revision++;

    internal static string? Hex(string? input)
    {
        string value = (input ?? string.Empty).Trim();
        if (value.StartsWith("#", StringComparison.Ordinal)) value = value.Substring(1);
        if (value.Length != 6) return null;
        foreach (char c in value)
            if (!Uri.IsHexDigit(c)) return null;
        return value.ToUpperInvariant();
    }

    internal void Normalize()
    {
        ContextLines = Math.Max(1, Math.Min(2, ContextLines));
        BoardOriginal = Hex(BoardOriginal) ?? "FFFFFF";
        BoardTranslation = Hex(BoardTranslation) ?? "CCFFE5";
        BoardContext = Hex(BoardContext) ?? "BBC4D2";
    }
}
