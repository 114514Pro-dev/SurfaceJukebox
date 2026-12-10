using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SurfaceJukebox.Config;
using Logger = LabApi.Features.Console.Logger;

namespace SurfaceJukebox.Tower;

/// <summary>A local audio file or an unresolved cloud track.</summary>
internal sealed class LibraryTrack
{
    public LibraryTrack(string path, string title, string playlist, string? session = null, string? playlistId = null, string? trackId = null)
    {
        Path = path;
        Title = title;
        Playlist = playlist;
        Session = session;
        PlaylistId = playlistId;
        TrackId = trackId;
    }

    /// <summary>Local path or stable virtual key; never a signed playback URL.</summary>
    public string Path { get; }

    public string Title { get; }

    public string Playlist { get; }

    public string? Session { get; }

    public string? PlaylistId { get; }

    public string? TrackId { get; }

    public bool IsOnline => Session != null || PlaylistId != null || TrackId != null;

    public bool HasSameIdentity(LibraryTrack other) => IsOnline == other.IsOnline && (IsOnline
        ? Session == other.Session && PlaylistId == other.PlaylistId && TrackId == other.TrackId
        : string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase));
}

/// <summary>An immutable scan result: every track, grouped into playlists.</summary>
internal sealed class LibrarySnapshot
{
    public const string AllPlaylist = "全部";

    public static LibrarySnapshot Empty { get; } = new([], DateTime.MinValue, []);

    public LibrarySnapshot(IReadOnlyList<LibraryTrack> tracks, DateTime scannedAtUtc, IReadOnlyList<string> problems)
    {
        Tracks = tracks;
        ScannedAtUtc = scannedAtUtc;
        Problems = problems;
        Playlists = new[] { AllPlaylist }
            .Concat(tracks.Select(t => t.Playlist).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            .ToArray();
    }

    public IReadOnlyList<LibraryTrack> Tracks { get; }

    /// <summary>「全部」 first, then folders by name.</summary>
    public IReadOnlyList<string> Playlists { get; }

    public DateTime ScannedAtUtc { get; }

    public IReadOnlyList<string> Problems { get; }

    public IReadOnlyList<LibraryTrack> TracksIn(string playlist)
    {
        if (string.Equals(playlist, AllPlaylist, StringComparison.Ordinal) || !Playlists.Contains(playlist, StringComparer.OrdinalIgnoreCase))
        {
            return Tracks;
        }

        return Tracks.Where(t => string.Equals(t.Playlist, playlist, StringComparison.OrdinalIgnoreCase)).ToArray();
    }
}

/// <summary>
/// Indexes the local tower music folders. Scans read only directory listings (no audio is opened), run on
/// a worker thread, and publish a new immutable snapshot; the game thread reads <see cref="Current"/>.
/// Audio is decoded one track at a time, on demand, by the shared decoder.
/// </summary>
internal sealed class MusicLibrary
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".opus" };

    private readonly JukeboxConfig _config;
    private readonly string _configRoot;
    private readonly Services.MainThreadDispatcher _dispatcher;
    private int _scanning;

    public event Action<LibrarySnapshot>? Updated;

    public MusicLibrary(JukeboxConfig config, string configRoot, Services.MainThreadDispatcher dispatcher)
    {
        _config = config;
        _configRoot = configRoot;
        _dispatcher = dispatcher;
    }

    public LibrarySnapshot Current { get; private set; } = LibrarySnapshot.Empty;

    /// <summary>Starts a background scan unless one is running. <paramref name="done"/> runs on the game thread after subscribers update.</summary>
    public bool BeginScan(Action<LibrarySnapshot>? done = null)
    {
        if (Interlocked.Exchange(ref _scanning, 1) != 0)
        {
            return false;
        }

        Task.Run(() =>
        {
            LibrarySnapshot snapshot;
            try
            {
                snapshot = Scan();
            }
            catch (Exception ex)
            {
                Logger.Warn($"[SurfaceJukebox] Tower music scan failed: {ex.GetBaseException().Message}");
                snapshot = new LibrarySnapshot(Current.Tracks, DateTime.UtcNow, [ex.GetBaseException().Message]);
            }

            _dispatcher.Enqueue(() =>
            {
                Current = snapshot;
                Volatile.Write(ref _scanning, 0);
                Updated?.Invoke(snapshot);
                Logger.Info($"[SurfaceJukebox] Tower music: {snapshot.Tracks.Count} tracks in {snapshot.Playlists.Count - 1} playlists from {string.Join(", ", ResolvedFolders())}.");
                done?.Invoke(snapshot);
            });
        });
        return true;
    }

    /// <summary>The folders actually scanned, resolved to absolute paths.</summary>
    public IEnumerable<string> ResolvedFolders()
    {
        foreach (string folder in _config.LibraryFolders ?? [])
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                continue;
            }

            string expanded = Environment.ExpandEnvironmentVariables(folder.Trim().Trim('"'));
            yield return Path.GetFullPath(Path.IsPathRooted(expanded) ? expanded : Path.Combine(_configRoot, expanded));
        }
    }

    private LibrarySnapshot Scan()
    {
        List<LibraryTrack> tracks = new();
        List<string> problems = new();
        int limit = Math.Max(1, _config.MaxTracks);
        int skipped = 0;
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (string root in ResolvedFolders())
        {
            if (!Directory.Exists(root))
            {
                try
                {
                    Directory.CreateDirectory(root);
                }
                catch (Exception ex)
                {
                    problems.Add($"{root}: {ex.GetBaseException().Message}");
                    continue;
                }
            }

            string rootName = new DirectoryInfo(root).Name;
            SearchOption option = _config.ScanSubfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.*", option);
            }
            catch (Exception ex)
            {
                problems.Add($"{root}: {ex.GetBaseException().Message}");
                continue;
            }

            foreach (string file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (!Extensions.Contains(Path.GetExtension(file)) || !seen.Add(file))
                {
                    continue;
                }

                if (tracks.Count >= limit)
                {
                    skipped++;
                    continue;
                }

                tracks.Add(new LibraryTrack(file, TitleOf(file), PlaylistOf(root, rootName, file)));
            }
        }

        if (skipped > 0)
        {
            problems.Add($"max_tracks ({limit}) reached; {skipped} files were not indexed.");
            Logger.Warn($"[SurfaceJukebox] Tower music: max_tracks ({limit}) reached; {skipped} files were not indexed.");
        }

        return new LibrarySnapshot(tracks, DateTime.UtcNow, problems);
    }

    /// <summary>Top-level subfolder under the root, or the root's own name for loose files.</summary>
    private static string PlaylistOf(string root, string rootName, string file)
    {
        string relative = file.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        int slash = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        return slash > 0 ? relative.Substring(0, slash) : rootName;
    }

    /// <summary>File name without extension, leading track numbers ("01 - ", "03. ") and underscores.</summary>
    internal static string TitleOf(string file)
    {
        string name = Path.GetFileNameWithoutExtension(file).Replace('_', ' ').Trim();
        int i = 0;
        while (i < name.Length && char.IsDigit(name[i]))
        {
            i++;
        }

        if (i > 0 && i <= 3 && i < name.Length)
        {
            int j = i;
            while (j < name.Length && (name[j] == ' ' || name[j] == '.' || name[j] == '-' || name[j] == ')'))
            {
                j++;
            }

            if (j > i && j < name.Length)
            {
                name = name.Substring(j);
            }
        }

        return name.Length == 0 ? Path.GetFileName(file) : name;
    }
}
