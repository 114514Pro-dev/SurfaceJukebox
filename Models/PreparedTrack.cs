namespace SurfaceJukebox.Models;

/// <summary>
/// A track decoded to 48 kHz mono float PCM in the cache folder. Playback streams the file frame by
/// frame, so a long track never sits in memory as one large array.
/// </summary>
internal sealed class PreparedTrack
{
    public PreparedTrack(TrackSource source, string pcmPath, long sampleCount, float durationSeconds, TrackInfo info)
    {
        Source = source;
        Info = info;
        PcmPath = pcmPath;
        SampleCount = sampleCount;
        DurationSeconds = durationSeconds;
    }

    public TrackSource Source { get; }

    /// <summary>Artist, credit line and timed lyrics from the file's tags and sidecars.</summary>
    public TrackInfo Info { get; }

    /// <summary>Raw little-endian f32 mono PCM at 48 kHz.</summary>
    public string PcmPath { get; }

    public long SampleCount { get; }

    public float DurationSeconds { get; }
}
