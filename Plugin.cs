using System;
using System.IO;
using System.Collections.Generic;
using SurfaceJukebox.Tower;
using UnityEngine;
using SurfaceJukebox.Config;
using SurfaceJukebox.Services;
using LabApi.Features;
using LabApi.Loader;
using LabApi.Loader.Features.Plugins;

namespace SurfaceJukebox;

public sealed class SurfaceJukeboxPlugin : Plugin<JukeboxConfig>
{
    private Services.MainThreadDispatcher? _dispatcher;
    private NeteaseCatalogClient? _netease;
    private AudioDecodeService? _decoder;
    private readonly List<LocalJukebox> _stations = new();

    internal static MusicLibrary? Library { get; private set; }

    public override string Name => "Surface Jukebox";
    public override string Description => "Local wall jukeboxes and an admin tower player with timed lyrics.";
    public override string Author => "114514Pro";
    public override Version Version => new(1, 3, 0);
    public override Version RequiredApiVersion => new(LabApiProperties.CompiledVersion);

    private static string? ReadBridgeToken()
    {
        string? token = Environment.GetEnvironmentVariable("GMP_NETEASE_BRIDGE_TOKEN");
        if (token != null) return token;
        string root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(root)) return null;
        string path = System.IO.Path.Combine(root, "global-music-player",
            LabApi.Features.Wrappers.Server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), "bridge-token");
        try
        {
            if (!System.IO.File.Exists(path)) return null;
            return System.IO.File.ReadAllText(path).TrimEnd('\r', '\n');
        }
        catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
        {
            LabApi.Features.Console.Logger.Warn("[SurfaceJukebox] 无法读取此端口的网易云连接密钥。");
            return null;
        }
    }

    public override void Enable()
    {
        string root = this.GetConfigDirectory().FullName;
        Directory.CreateDirectory(Path.Combine(root, "tower-music"));
        Config.Lyrics ??= new();
        Config.Lyrics.Normalize();
        _dispatcher = new Services.MainThreadDispatcher();
        _decoder = new AudioDecodeService(Config);
        string? bridgeToken = ReadBridgeToken();
        string portSetting = Environment.GetEnvironmentVariable("GMP_NETEASE_BRIDGE_PORT") ?? "18766";
        if (NeteaseCatalogClient.ValidToken(bridgeToken))
        {
            if (ushort.TryParse(portSetting, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ushort port) && port != 0)
                _netease = new NeteaseCatalogClient(bridgeToken!, port);
            else
                LabApi.Features.Console.Logger.Warn("[SurfaceJukebox] 网易云连接端口无效，在线歌单未启用。");
        }
        else if (!string.IsNullOrEmpty(bridgeToken))
            LabApi.Features.Console.Logger.Warn("[SurfaceJukebox] 网易云连接密钥格式无效，在线歌单未启用。");
        var library = new MusicLibrary(Config, root, _dispatcher);
        Library = library;
        var ids = new HashSet<byte>();
        void Add(string site, string heading, byte id, LocateJukebox locate, bool adminTower = false, float panelScale = 1f)
        {
            if (!ids.Add(id))
            {
                LabApi.Features.Console.Logger.Error($"[SurfaceJukebox] Skipping {site}: speaker controller {id} is already in use.");
                return;
            }
            _stations.Add(new LocalJukebox(Config, _decoder, _dispatcher, root, library, site, heading, id, locate, adminTower, panelScale, _netease));
        }
        Add("surface", "地表点唱机", Config.SpeakerControllerId, LocalJukebox.LocateCourtyard);
        if (Config.TowerEnabled)
            Add("tower", "管理塔点唱机", Config.TowerSpeakerControllerId, LocateTower, adminTower: true);
        if (Config.FacilityJukeboxesEnabled)
        {
            Add("scp914", "914 点唱机", Config.Scp914SpeakerControllerId, Scp914Mount.TryLocate);
            Add("warhead", "地表核弹室点唱机", Config.WarheadSpeakerControllerId, WarheadMount.TryLocate);
            Add("elevator-a", "A 电梯点唱机", Config.ElevatorASpeakerControllerId, LocateA);
            Add("elevator-b", "B 电梯点唱机", Config.ElevatorBSpeakerControllerId, LocateB);
        }
        _dispatcher.Enable();
        foreach (var station in _stations) station.Enable();
        library.BeginScan();
    }

    private bool LocateTower(out Vector3 panel, out Quaternion rotation, out Vector3 lyrics)
    {
        panel = Config.TowerPanelPosition;
        rotation = Quaternion.Euler(Config.TowerPanelRotation);
        lyrics = Config.TowerLyricBoardPosition;
        return true;
    }

    private static bool LocateA(out Vector3 panel, out Quaternion rotation, out Vector3 lyrics)
        => ElevatorMount.TryLocate(true, out panel, out rotation, out lyrics);

    private static bool LocateB(out Vector3 panel, out Quaternion rotation, out Vector3 lyrics)
        => ElevatorMount.TryLocate(false, out panel, out rotation, out lyrics);

    public override void Disable()
    {
        foreach (var station in _stations) station.Disable();
        _stations.Clear();
        Library = null;
        _netease?.Dispose();
        _netease = null;
        _decoder?.Dispose();
        _dispatcher?.Disable();
        _decoder = null;
        _dispatcher = null;
    }
}

