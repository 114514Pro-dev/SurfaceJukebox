namespace SurfaceJukebox.Models;

/// <summary>Where a track's audio comes from: a local server file or a direct media URL.</summary>
internal sealed class TrackSource
{
    public TrackSource(string title, string location, string cacheKey, bool isLocalFile, bool redactLocation = false, TrackInfo? info = null)
    {
        Title = title;
        Location = location;
        CacheKey = cacheKey;
        IsLocalFile = isLocalFile;
        RedactLocation = redactLocation;
        Info = info;
    }

    /// <summary>Display name. Defaults to the file or URL name; catalogs override it.</summary>
    public string Title { get; }

    /// <summary>Full local path or absolute URL handed to ffmpeg.</summary>
    public string Location { get; }

    /// <summary>Stable identity of the audio content, used to name the decoded PCM cache file.</summary>
    public string CacheKey { get; }

    public bool IsLocalFile { get; }

    public TrackInfo? Info { get; }

    public bool RedactLocation { get; }

    public TrackSource WithTitle(string? title) => string.IsNullOrWhiteSpace(title) ? this : new TrackSource(title!.Trim(), Location, CacheKey, IsLocalFile, RedactLocation, Info);
}
