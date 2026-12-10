using System;
using System.IO;
using System.Linq;
using SurfaceJukebox.Models;
using SurfaceJukebox.Utilities;

namespace SurfaceJukebox.Services;

internal enum TrackSourceError
{
    None,
    Empty,
    Unsupported,
    FileNotFound,
}

/// <summary>
/// Turns what a person typed, or a catalog entry, into a <see cref="TrackSource"/>. Accepts local server
/// audio files (absolute, or relative to <c>relativeRoot</c>), <c>file://</c> URLs and direct media URLs.
/// Nothing here touches the network; the check is purely syntactic plus a local existence test.
/// </summary>
internal static class TrackSourceParser
{
    private static readonly string[] MediaExtensions = [".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".opus"];

    public static bool TryParse(string? input, string? relativeRoot, out TrackSource source, out TrackSourceError error)
    {
        source = null!;
        string trimmed = (input ?? string.Empty).Trim().Trim('"');
        if (trimmed.Length == 0)
        {
            error = TrackSourceError.Empty;
            return false;
        }

        Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri);
        if (uri != null && !uri.IsFile && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            if (!LooksLikeMedia(uri.AbsolutePath))
            {
                error = TrackSourceError.Unsupported;
                return false;
            }

            string name = Uri.UnescapeDataString(uri.Segments.LastOrDefault()?.Trim('/') ?? string.Empty);
            source = new TrackSource(
                StripExtension(name.Length == 0 ? "Direct audio" : name),
                trimmed,
                "url-" + HashUtility.Sha256Short(trimmed),
                isLocalFile: false);
            error = TrackSourceError.None;
            return true;
        }

        string path = uri != null && uri.IsFile ? uri.LocalPath : trimmed;
        if (!Path.IsPathRooted(path) && !string.IsNullOrWhiteSpace(relativeRoot))
        {
            path = Path.Combine(relativeRoot, path);
        }

        if (!LooksLikeMedia(path))
        {
            error = TrackSourceError.Unsupported;
            return false;
        }

        if (!Path.IsPathRooted(path) || !File.Exists(path))
        {
            error = TrackSourceError.FileNotFound;
            return false;
        }

        FileInfo file = new(path);
        string identity = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        source = new TrackSource(
            StripExtension(file.Name),
            file.FullName,
            "file-" + HashUtility.Sha256Short(identity),
            isLocalFile: true);
        error = TrackSourceError.None;
        return true;
    }

    private static bool LooksLikeMedia(string path)
    {
        string extension;
        try
        {
            extension = Path.GetExtension(path).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return false;
        }

        return MediaExtensions.Contains(extension);
    }

    private static string StripExtension(string name)
    {
        string stripped = Path.GetFileNameWithoutExtension(name);
        return string.IsNullOrWhiteSpace(stripped) ? name : stripped;
    }
}
