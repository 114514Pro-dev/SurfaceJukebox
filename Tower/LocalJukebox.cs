using System;
using System.IO;
using SurfaceJukebox.Config;
using SurfaceJukebox.Models;
using SurfaceJukebox.Services;
using LabApi.Events.Handlers;
using LabApi.Events.Arguments.ServerEvents;
using LabApi.Features.Wrappers;
using Mirror;
using PlayerRoles;
using UnityEngine;
using Logger = LabApi.Features.Console.Logger;

namespace SurfaceJukebox.Tower;

internal delegate bool LocateJukebox(out Vector3 panel, out Quaternion rotation, out Vector3 lyrics);

/// <summary>A local transport controlled from its wall panel.</summary>
internal sealed class LocalJukebox
{
    private const float Radius = 25f;
    private readonly LocateJukebox _locate;
    private readonly string _site;
    private readonly bool _adminTower;
    private static readonly Vector3 NtfArrival = new(131.5f, 295.4f, -46.2f);
    private static readonly Vector3 GateA = new(37.6f, 290.71f, -42.82f);
    private readonly JukeboxConfig _config;
    private readonly StationLayout _layout = new();
    private readonly TowerAudience _viewers;
    private readonly TowerPanel _panel;
    private readonly TowerLyricBoard _lyrics;
    private readonly TowerJukebox _transport;
    private readonly MusicSpeaker _speaker;
    private bool _mounted;
    private bool _dirty = true;
    private float _nextMount;
    private float _nextRefresh;
    private float _nextPress;

    public LocalJukebox(JukeboxConfig config, AudioDecodeService decoder, Services.MainThreadDispatcher dispatcher,
        string configRoot, MusicLibrary library,
        string site, string heading, byte controllerId, LocateJukebox locate, bool adminTower, float panelScale, NeteaseCatalogClient? online)
    {
        _config = config;
        _site = site;
        _adminTower = adminTower;
        _locate = locate;
        _layout.Panel.Scale = panelScale;
        _viewers = new TowerAudience(new TowerArea(_layout), Radius, Radius + 2f);
        _panel = new TowerPanel(_layout, _viewers, adminTower ? heading : $"{heading} · {Radius:0} 米");
        _lyrics = new TowerLyricBoard(_layout, _viewers, config.Lyrics, snapToBoard: adminTower);
        var store = new TowerStateStore(Path.Combine(configRoot, $"{site}-jukebox-state.json"));
        store.Load();
        _speaker = new MusicSpeaker(controllerId, Hears,
            () => Mathf.Clamp01(store.State.VolumePercent / 100f), () => _layout.Panel.Position, Radius, spatial: !adminTower);
        _transport = new TowerJukebox(config, decoder, dispatcher, _speaker, library, store, online);
    }

    /// <summary>Safe on the audio path: any wrapper failure counts as out of range.</summary>
    private bool Hears(Player player)
    {
        if (!_mounted) return false;
        try
        {
            Player? listener = player.Role is RoleTypeId.Spectator or RoleTypeId.Overwatch ? player.CurrentlySpectating : player;
            if (listener?.IsAlive != true) return false;
            if (_adminTower) return new Bounds(_config.TowerBoundsCenter, _config.TowerBoundsSize).Contains(listener.Position);
            return (listener.Position - _layout.Panel.Position).sqrMagnitude < Radius * Radius;
        }
        catch
        {
            return false;
        }
    }

    public void Enable()
    {
        _transport.Changed += OnChanged;
        _transport.Enable();
        ServerEvents.WaitingForPlayers += Reset;
        ServerEvents.MapGenerated += OnMapGenerated;
        StaticUnityMethods.OnUpdate += Update;
    }

    public void Disable()
    {
        StaticUnityMethods.OnUpdate -= Update;
        ServerEvents.WaitingForPlayers -= Reset;
        ServerEvents.MapGenerated -= OnMapGenerated;
        _transport.Changed -= OnChanged;
        _transport.Disable();
        Clear();
    }

    // A newly generated layout can rotate or move a room even when the old toys still exist.
    private void OnMapGenerated(MapGeneratedEventArgs _) => Reset();

    private void Reset()
    {
        _transport.Stop(null, out _);
        _speaker.Destroy();
        Clear();
        _nextMount = _nextPress = _nextRefresh = 0;
    }

    private void Clear()
    {
        _mounted = false;
        _panel.Clear();
        _lyrics.Clear();
        _viewers.Reset();
        _panel.PageStart = 0;
        _dirty = true;
    }

    private void OnChanged() => _dirty = true;

    private void Update()
    {
        if (!NetworkServer.active) return;
        float now = Time.realtimeSinceStartup;
        if (_mounted && _panel.IsStale) Reset();
        if (!_mounted)
        {
            if (now < _nextMount) return;
            _nextMount = now + 5f;
            if (!_locate(out var centre, out var rotation, out var lyricCentre)) return;
            _layout.Panel.Position = centre;
            _layout.Panel.Rotation = rotation.eulerAngles;
            _layout.LyricBoardPosition = lyricCentre;
            _layout.LyricBoardRotation = _adminTower ? _config.TowerLyricBoardRotation : rotation.eulerAngles;
            _layout.BoundsMin = _layout.BoundsMax = centre;
            try { _panel.Build(Actions()); }
            catch (InvalidOperationException) { Clear(); return; }
            _mounted = true;
            Logger.Info($"[SurfaceJukebox] {_site} jukebox at {_layout.Panel.Position}, yaw {_layout.Panel.Rotation.y:0}, radius {Radius:0} m.");
        }

        if (now >= _nextRefresh)
        {
            _nextRefresh = now + 0.25f;
            _viewers.Refresh();
            if (_dirty)
            {
                _panel.Render(_transport, string.Empty);
                _dirty = false;
            }
            if (_viewers.ViewerCount > 0) _panel.RenderProgress(_transport);
        }
        var info = _config.ShowLyrics && _viewers.ViewerCount > 0 && (_transport.State is PlaybackState.Playing or PlaybackState.Paused)
            ? _transport.TrackInfo : null;
        _lyrics.Update(info, _transport.ElapsedSeconds, now);
    }

    internal static bool LocateCourtyard(out Vector3 panel, out Quaternion rotation, out Vector3 lyrics)
    {
        panel = lyrics = default;
        rotation = Quaternion.identity;
        // Face Gate A from the NTF arrival. The right-hand ray finds the inside face of the east wall.
        Vector3 north = Vector3.ProjectOnPlane(GateA - NtfArrival, Vector3.up).normalized;
        Vector3 east = Vector3.Cross(Vector3.up, north);
        // Use the bay immediately right of the CCTV pillar, centred between x=114 and x=122. The face at
        // x=132 is a narrow recess alongside a moving door, with its sign projecting over the words.
        Vector3 origin = new(117.46f, 295.95f, -36.4f);
        int mask = LayerMask.GetMask("Default");
        if (!Physics.Raycast(origin, east, out var wall, 6f, mask, QueryTriggerInteraction.Ignore)
            || Vector3.Dot(wall.normal, -east) < 0.95f) return false;
        rotation = Quaternion.LookRotation(-wall.normal, Vector3.up);
        var right = rotation * Vector3.right;
        // Require continuous masonry behind the outer edges of both the player and the lyric column.
        foreach (float edge in new[] { -1.2f, 1.2f, 2.8f })
        {
            Vector3 expected = wall.point + right * edge;
            if (!Physics.Raycast(expected + wall.normal * 0.4f, -wall.normal, out var sample, 0.5f,
                mask, QueryTriggerInteraction.Ignore) || (sample.point - expected).sqrMagnitude > 0.0025f
                || Vector3.Dot(sample.normal, wall.normal) < 0.95f) return false;
        }
        panel = wall.point + wall.normal * 0.025f;
        lyrics = panel + right * 2.13f;
        return true;
    }

    private TowerPanelActions Actions() => new()
    {
        PlayPause = p => Press(p, () => _transport.TogglePause(p, out _)),
        Stop = p => Press(p, () => _transport.Stop(p, out _)),
        Previous = p => Press(p, () => _transport.Previous(p, out _)),
        Next = p => Press(p, () => _transport.Next(p, out _)),
        Back = p => Press(p, () => _transport.SeekTo(_transport.ElapsedSeconds - 5f, out _)),
        Forward = p => Press(p, () => _transport.SeekTo(_transport.ElapsedSeconds + 5f, out _)),
        VolumeDown = p => Press(p, () => _transport.SetVolumePercent(_transport.Settings.VolumePercent - 10)),
        VolumeUp = p => Press(p, () => _transport.SetVolumePercent(_transport.Settings.VolumePercent + 10)),
        Mode = p => Press(p, () => _transport.CycleMode()),
        Playlist = p => Press(p, () => { if (_transport.CyclePlaylist(out _)) _panel.PageStart = 0; }),
        Source = p => Press(p, () => { if (_transport.SetSource(!_transport.UsesNetEase, out _)) _panel.PageStart = 0; }),
        PageUp = p => Press(p, () => _panel.PageStart -= TowerPanel.RowsPerPage),
        PageDown = p => Press(p, () => _panel.PageStart += TowerPanel.RowsPerPage),
        Row = (p, index) => Press(p, () => _transport.PlayIndex(index, p, out _)),
    };

    private void Press(Player player, Action action)
    {
        if (!_mounted || !player.IsAlive || (player.Position - _layout.Panel.Position).sqrMagnitude > 16f) return;
        if (_adminTower && !(player.RemoteAdminAccess && player.HasPermission(PlayerPermissions.Broadcasting))) return;
        float now = Time.realtimeSinceStartup;
        if (now < _nextPress) return;
        _nextPress = now + 0.22f;
        action();
        _dirty = true;
    }
}
