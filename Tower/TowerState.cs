using System;
using System.IO;
using System.Text.Json;
using Logger = LabApi.Features.Console.Logger;

namespace SurfaceJukebox.Tower;

internal enum TowerPlayMode
{
    /// <summary>Play the playlist in order and loop.</summary>
    LoopAll,

    /// <summary>Repeat the current track.</summary>
    LoopOne,

    /// <summary>Shuffle the playlist; every track once before any repeats.</summary>
    Shuffle,

    /// <summary>Play the playlist in order and stop at the end.</summary>
    Sequential,
}

/// <summary>Choices made from the wall player; survives round and server restarts.</summary>
public sealed class TowerState
{
    public string Playlist { get; set; } = LibrarySnapshot.AllPlaylist;

    public int Mode { get; set; } = (int)TowerPlayMode.LoopAll;

    /// <summary>Tower volume in percent, 0-100.</summary>
    public int VolumePercent { get; set; } = 80;

    /// <summary>Last track path, so the cursor starts where the party left off.</summary>
    public string LastTrack { get; set; } = string.Empty;
}

/// <summary>Atomic JSON persistence for <see cref="TowerState"/>, used by the Surface jukebox.</summary>
internal sealed class TowerStateStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;

    public TowerStateStore(string path) => _path = path;

    public TowerState State { get; private set; } = Fresh();

    private static TowerState Fresh() => new();

    public void Load()
    {
        State = Fresh();
        if (!File.Exists(_path))
        {
            return;
        }

        try
        {
            State = JsonSerializer.Deserialize<TowerState>(File.ReadAllText(_path), Json) ?? Fresh();
            State.Playlist ??= LibrarySnapshot.AllPlaylist;
            State.LastTrack ??= string.Empty;
            State.VolumePercent = Math.Max(0, Math.Min(100, State.VolumePercent));
            if (!Enum.IsDefined(typeof(TowerPlayMode), State.Mode))
            {
                State.Mode = (int)TowerPlayMode.LoopAll;
            }

        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Logger.Warn($"[SurfaceJukebox] Tower state {_path} is unreadable ({e.Message}); using defaults.");
            State = Fresh();
        }
    }

    public bool Save()
    {
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(State, Json);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            using (FileStream stream = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }

            if (File.Exists(_path)) File.Replace(temp, _path, _path + ".bak");
            else File.Move(temp, _path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Logger.Warn($"[SurfaceJukebox] Could not save tower state to {_path}: {e.Message}");
            return false;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
        }
    }
}
