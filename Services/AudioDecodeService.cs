using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SurfaceJukebox.Config;
using SurfaceJukebox.Models;
using LabApi.Features.Wrappers;
using LabApi.Loader.Features.Paths;

namespace SurfaceJukebox.Services;

/// <summary>
/// Decodes a <see cref="TrackSource"/> to 48 kHz mono float PCM with ffmpeg, caching the result on disk
/// by content identity and pruning the least recently used files above <c>cache_max_mb</c>. One decode
/// runs at a time so a burst of requests cannot fork a dozen ffmpegs.
/// </summary>
internal sealed class AudioDecodeService : IDisposable
{
    private const int SampleRate = 48000;
    private readonly JukeboxConfig _config;
    private readonly SemaphoreSlim _decodeLock = new(1, 1);
    private readonly TrackInfoReader _info;

    public AudioDecodeService(JukeboxConfig config)
    {
        _config = config;
        _info = new TrackInfoReader(config);
    }

    public async Task<PreparedTrack> PrepareAsync(TrackSource source, CancellationToken cancellationToken)
    {
        string pcmPath = await EnsureDecodedAsync(source, cancellationToken).ConfigureAwait(false);
        long bytes = new FileInfo(pcmPath).Length;
        long samples = bytes / sizeof(float);
        if (samples == 0)
        {
            TryDelete(pcmPath);
            throw new InvalidOperationException("ffmpeg produced an empty audio file.");
        }

        TrackInfo info = source.Info ?? _info.Read(source);
        return new PreparedTrack(source, pcmPath, samples, (float)samples / SampleRate, info);
    }

    /// <summary>Decodes into the cache ahead of time without opening the result; used to prefetch the next track.</summary>
    public async Task WarmAsync(TrackSource source, CancellationToken cancellationToken)
    {
        await EnsureDecodedAsync(source, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> EnsureDecodedAsync(TrackSource source, CancellationToken cancellationToken)
    {
        await _decodeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string cacheDirectory = GetCacheDirectory();
            Directory.CreateDirectory(cacheDirectory);
            int maxSeconds = Math.Max(1, _config.MaxTrackSeconds);
            string pcmPath = Path.Combine(cacheDirectory, $"{source.CacheKey}-{maxSeconds}.f32le");

            if (File.Exists(pcmPath))
            {
                Touch(pcmPath);
            }
            else
            {
                await RunFfmpegAsync(source, pcmPath, maxSeconds, cancellationToken).ConfigureAwait(false);
                PruneCache(cacheDirectory, keep: pcmPath);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return pcmPath;
        }
        finally
        {
            _decodeLock.Release();
        }
    }

    /// <summary>
    /// Keeps the decoded cache under <c>cache_max_mb</c> by deleting the least recently used files. A file
    /// that is open for playback cannot be deleted on Windows unless opened with delete sharing; playback
    /// opens it that way, and any other failure just leaves the file for the next prune.
    /// </summary>
    private void PruneCache(string cacheDirectory, string keep)
    {
        long limit = Math.Max(256L, _config.CacheMaxMb) * 1024L * 1024L;
        try
        {
            FileInfo[] files = new DirectoryInfo(cacheDirectory).GetFiles("*.f32le");
            long total = 0;
            foreach (FileInfo file in files)
            {
                total += file.Length;
            }

            if (total <= limit)
            {
                return;
            }

            Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            foreach (FileInfo file in files)
            {
                if (total <= limit)
                {
                    break;
                }

                if (string.Equals(file.FullName, Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                long length = file.Length;
                if (TryDelete(file.FullName))
                {
                    total -= length;
                }
            }
        }
        catch (Exception ex)
        {
            LabApi.Features.Console.Logger.Warn($"[SurfaceJukebox] Cache prune failed: {ex.GetBaseException().Message}");
        }
    }

    private static void Touch(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch
        {
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _decodeLock.Dispose();
    }

    private async Task RunFfmpegAsync(TrackSource source, string outputPath, int maxSeconds, CancellationToken cancellationToken)
    {
        string tempPath = outputPath + ".tmp";
        if (File.Exists(tempPath))
        {
            File.Delete(tempPath);
        }

        string args = string.Join(
            " ",
            "-hide_banner",
            "-loglevel error",
            "-nostdin",
            "-y",
            "-t " + maxSeconds.ToString(CultureInfo.InvariantCulture),
            "-i " + Quote(source.Location),
            "-vn",
            "-ac 1",
            "-ar 48000",
            "-f f32le",
            Quote(tempPath));

        using Process process = new()
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _config.FfmpegPath,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            },
            EnableRaisingEvents = true,
        };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not start ffmpeg at '{_config.FfmpegPath}': {ex.GetBaseException().Message}", ex);
        }

        using CancellationTokenRegistration registration = cancellationToken.Register(() => KillQuietly(process));

        Task<string> stderr = process.StandardError.ReadToEndAsync();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        int timeoutMs = (maxSeconds + 60) * 1000;
        bool exited = await Task.Run(() => process.WaitForExit(timeoutMs), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (!exited)
        {
            KillQuietly(process);
            throw new InvalidOperationException("ffmpeg timed out while decoding audio.");
        }

        if (process.ExitCode != 0)
        {
            if (source.RedactLocation) throw new InvalidOperationException("无法解码网易云在线音源。");
            throw new InvalidOperationException("ffmpeg failed: " + TrimProcessOutput(await stderr.ConfigureAwait(false), await stdout.ConfigureAwait(false)));
        }

        if (!File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
        {
            throw new InvalidOperationException("ffmpeg finished but produced no PCM output.");
        }

        if (File.Exists(outputPath))
        {
            File.Delete(outputPath);
        }

        File.Move(tempPath, outputPath);
    }

    private string GetCacheDirectory()
    {
        string configured = _config.CacheDirectory ?? string.Empty;
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string port = Server.Port.ToString(CultureInfo.InvariantCulture);
        string expanded = configured.Replace("%APPDATA%", appData).Replace("{port}", port);

        if (string.IsNullOrWhiteSpace(expanded))
        {
            expanded = Path.Combine(PathManager.Configs.FullName, port, "Surface Jukebox", "cache");
        }

        return Path.GetFullPath(expanded);
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch
        {
        }
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

    private static string TrimProcessOutput(string stderr, string stdout)
    {
        string output = (string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim();
        if (output.Length > 700)
        {
            output = output.Substring(0, 700) + "...";
        }

        return string.IsNullOrWhiteSpace(output) ? "unknown ffmpeg error" : output;
    }
}
