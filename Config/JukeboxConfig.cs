using System.Collections.Generic;
using SurfaceJukebox.Tower;
using UnityEngine;

namespace SurfaceJukebox.Config;

public sealed class JukeboxConfig
{
    public byte SpeakerControllerId { get; set; } = 242;
    public byte TowerSpeakerControllerId { get; set; } = 241;
    public byte Scp914SpeakerControllerId { get; set; } = 243;
    public byte WarheadSpeakerControllerId { get; set; } = 244;
    public byte ElevatorASpeakerControllerId { get; set; } = 245;
    public byte ElevatorBSpeakerControllerId { get; set; } = 246;
    public bool TowerEnabled { get; set; } = true;
    public bool FacilityJukeboxesEnabled { get; set; } = true;
    public Vector3 TowerPanelPosition { get; set; } = new(38.9f, 314.85f, -28.2f);
    public Vector3 TowerPanelRotation { get; set; } = Vector3.zero;
    public Vector3 TowerLyricBoardPosition { get; set; } = new(41.82f, 314.50f, -28.95f);
    public Vector3 TowerLyricBoardRotation { get; set; } = new(0f, 35f, 0f);
    public Vector3 TowerBoundsCenter { get; set; } = new(39f, 314.8f, -32.05f);
    public Vector3 TowerBoundsSize { get; set; } = new(8.8f, 4.4f, 8.7f);
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string CacheDirectory { get; set; } = "";
    public int CacheMaxMb { get; set; } = 4096;
    public int MaxTrackSeconds { get; set; } = 600;
    public int MaxTracks { get; set; } = 500;
    public float PrefetchSeconds { get; set; } = 25f;
    public List<string> LibraryFolders { get; set; } = ["tower-music"];
    public bool ScanSubfolders { get; set; } = true;
    public bool ShowLyrics { get; set; } = true;
    public LyricAppearance Lyrics { get; set; } = new();
}

internal sealed class StationLayout
{
    internal PanelLayout Panel { get; } = new();
    internal Vector3 BoundsMin { get; set; }
    internal Vector3 BoundsMax { get; set; }
    internal Vector3 LyricBoardPosition { get; set; }
    internal Vector3 LyricBoardRotation { get; set; }
}

internal sealed class PanelLayout
{
    internal Vector3 Position { get; set; }
    internal Vector3 Rotation { get; set; }
    internal float Scale { get; set; } = 1f;
}
