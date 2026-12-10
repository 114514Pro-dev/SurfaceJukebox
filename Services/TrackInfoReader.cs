using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using SurfaceJukebox.Config;
using SurfaceJukebox.Models;
using Logger = LabApi.Features.Console.Logger;

namespace SurfaceJukebox.Services;

/// <summary>
/// Reads a local track's tags with the configured ffmpeg (<c>-f ffmetadata</c>: headers only, no decoding) plus
/// optional sidecars beside it: <c>name.lrc</c> for timed lyrics and <c>name.credit.txt</c> for an attribution
/// line. Results are cached by the track's content identity. Runs on the decode worker; any failure just means
/// no extra info.
/// </summary>
internal sealed class TrackInfoReader
{
    private const int TimeoutMs = 10000;
    private const long MaxSidecarBytes = 256 * 1024;

    private readonly JukeboxConfig _config;
    private readonly ConcurrentDictionary<string, TrackInfo> _cache = new(StringComparer.Ordinal);

    public TrackInfoReader(JukeboxConfig config) => _config = config;

    public TrackInfo Read(TrackSource source)
    {
        if (!source.IsLocalFile)
        {
            return TrackInfo.Empty;
        }

        if (_cache.TryGetValue(source.CacheKey, out TrackInfo? cached))
        {
            return cached;
        }

        // Only a completed read is cached; a timeout or error is tried again the next time the track plays.
        TrackInfo? info = Load(source.Location);
        return info == null ? TrackInfo.Empty : _cache.GetOrAdd(source.CacheKey, info);
    }

    private TrackInfo? Load(string path)
    {
        try
        {
            Dictionary<string, string>? tags = Probe(path, string.Empty);

            // Ogg and Opus keep their comments on the audio stream, not the container.
            if (tags != null && StreamTagged(path) && tags.Keys.All(key => key == "encoder"))
            {
                tags = Probe(path, "-map_metadata 0:s:a:0 ");
            }

            if (tags == null)
            {
                return null;
            }

            string? lyrics = Sidecar(path, ".lrc");
            string? credit = Sidecar(path, ".credit.txt");
            return TrackTags.Compose(tags, lyrics, credit);
        }
        catch (Exception ex)
        {
            Logger.Debug($"[SurfaceJukebox] Could not read tags of {path}: {ex.GetBaseException().Message}");
            return null;
        }
    }

    private static bool StreamTagged(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".opus", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".oga", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The file's tags, or null when ffmpeg failed or took longer than <see cref="TimeoutMs"/>.</summary>
    private Dictionary<string, string>? Probe(string path, string mapping)
    {
        string ffmpeg = string.IsNullOrWhiteSpace(_config.FfmpegPath) ? "ffmpeg" : _config.FfmpegPath.Trim();
        using Process process = new()
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = "-v error -nostdin -i " + Quote(path) + " " + mapping + "-f ffmetadata -",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            },
        };

        process.Start();
        process.StandardError.ReadToEndAsync();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        if (!output.Wait(TimeoutMs) || !process.WaitForExit(TimeoutMs) || process.ExitCode != 0)
        {
            try
            {
                process.Kill();
            }
            catch
            {
            }

            return null;
        }

        return TrackTags.ParseFfmetadata(output.Result);
    }

    /// <summary><c>Song.flac</c> → <c>Song.lrc</c> (or <c>Song.flac.lrc</c>).</summary>
    private static string? Sidecar(string path, string suffix)
    {
        foreach (string candidate in new[] { Path.ChangeExtension(path, null) + suffix, path + suffix })
        {
            FileInfo file = new(candidate);
            if (file.Exists && file.Length <= MaxSidecarBytes)
            {
                return File.ReadAllText(candidate, Encoding.UTF8);
            }
        }

        return null;
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
}
