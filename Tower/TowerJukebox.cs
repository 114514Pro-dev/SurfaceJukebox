using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SurfaceJukebox.Config;
using SurfaceJukebox.Models;
using SurfaceJukebox.Services;
using SurfaceJukebox.Utilities;
using LabApi.Features.Wrappers;
using UnityEngine;
using Logger = LabApi.Features.Console.Logger;

namespace SurfaceJukebox.Tower;

/// <summary>Station playback from the local library and optional NetEase playlists.</summary>
internal sealed partial class TowerJukebox
{
    private const float RestartThresholdSeconds = 3f;

    private readonly JukeboxConfig _config;
    private readonly AudioDecodeService _decoder;
    private readonly Services.MainThreadDispatcher _dispatcher;
    private readonly MusicSpeaker _speaker;
    private readonly MusicLibrary _library;
    private readonly TowerStateStore _store;
    private readonly System.Random _random = new();
    private CancellationTokenSource? _cts;
    private int _generation;
    private bool _enabled;

    private IReadOnlyList<LibraryTrack> _tracks = Array.Empty<LibraryTrack>();
    private List<int> _order = new();
    private int _orderPos = -1;
    private LibraryTrack? _current;
    private (TrackInfo Info, float DurationSeconds)? _prepared;
    private string? _playbackProblem;
    private bool _prefetched;
    // Failure recovery: tracks that failed since the last explicit play, and the generation to advance from next tick.
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    private int _failAttempts;
    private int _retryGeneration = -1;
    private bool _retrying;

    public TowerJukebox(
        JukeboxConfig config,
        AudioDecodeService decoder,
        Services.MainThreadDispatcher dispatcher,
        MusicSpeaker speaker,
        MusicLibrary library,
        TowerStateStore store,
        NeteaseCatalogClient? online)
    {
        _config = config;
        _decoder = decoder;
        _dispatcher = dispatcher;
        _speaker = speaker;
        _library = library;
        _store = store;
        _online = online;
    }

    /// <summary>Raised on the game thread whenever anything the wall player shows changes.</summary>
    public event Action? Changed;


    public PlaybackState State { get; private set; } = PlaybackState.Stopped;

    public LibraryTrack? Current => _current;

    /// <summary>The visible playlist, in library order.</summary>
    public IReadOnlyList<LibraryTrack> Tracks => _tracks;

    /// <summary>Position of the current track in <see cref="Tracks"/>, or -1.</summary>
    public int CurrentIndex => _current == null ? -1 : IndexOfPath(_current.Path);

    public float ElapsedSeconds => _prepared == null ? 0f : _speaker.ElapsedSeconds;

    /// <summary>Loudness and beats of what is playing, for the tower lights.</summary>
    public AudioPulse? Pulse => _speaker.Pulse;

    public TrackInfo? TrackInfo => _prepared?.Info;

    public float DurationSeconds => _prepared?.DurationSeconds ?? 0f;



    public TowerState Settings => _store.State;

    public TowerPlayMode Mode => (TowerPlayMode)_store.State.Mode;

    public string Playlist => UsesNetEase ? _selectedOnline?.Label ?? "网易云" : _store.State.Playlist;

    public int TrackListVersion { get; private set; }

    public string? PlaybackProblem => _playbackProblem;

    public float Volume => Mathf.Clamp01(_store.State.VolumePercent / 100f);

    public LibrarySnapshot Library => _library.Current;

    public IEnumerable<string> LibraryFolders => _library.ResolvedFolders();

    public bool IsAudible => State == PlaybackState.Playing;

    public void Enable()
    {
        if (_enabled)
        {
            return;
        }

        _enabled = true;
        _cts = new CancellationTokenSource();
        LoadPlaylist();
        EnableOnline();
        StaticUnityMethods.OnUpdate += OnUpdate;
        _library.Updated += OnScanned;
    }

    public void Disable()
    {
        if (!_enabled)
        {
            return;
        }

        _library.Updated -= OnScanned;
        StaticUnityMethods.OnUpdate -= OnUpdate;
        _enabled = false;
        StopInternal(rearm: false);
        DisableOnline();
        _speaker.Destroy();
    }

    public bool PlayIndex(int index, Player? actor, out string response)
    {
        if (index < 0 || index >= _tracks.Count)
        {
            response = _tracks.Count == 0 ? EmptyLibraryText() : $"没有第 {index + 1} 首（当前歌单共 {_tracks.Count} 首）。";
            return false;
        }

        _orderPos = Math.Max(0, _order.IndexOf(index));
        LibraryTrack track = _tracks[index];
        Start(track);
        response = track.IsOnline ? $"准备播放：{track.Title}" : $"播放：{track.Title}";
        return true;
    }

    public bool TogglePause(Player? actor, out string response)
    {
        switch (State)
        {
            case PlaybackState.Playing:
                _speaker.Pause();
                State = PlaybackState.Paused;
                response = "已暂停。";
                break;
            case PlaybackState.Paused:
                if (_playlistLoad == PlaylistLoad.Refreshing)
                {
                    response = EmptyLibraryText();
                    return false;
                }

                _speaker.Resume();
                State = PlaybackState.Playing;
                response = "继续播放。";
                break;
            case PlaybackState.Preparing:
                response = "正在准备曲目，请稍候。";
                return false;
            default:
                return PlayFromCursor(out response);
        }

        RaiseChanged();
        return true;
    }

    public bool Next(Player? actor, out string response)
    {
        if (_tracks.Count == 0)
        {
            response = EmptyLibraryText();
            return false;
        }

        Advance(automatic: false);
        response = _current != null ? $"下一首：{_current.Title}" : "已到列表末尾。";
        return true;
    }

    public bool Previous(Player? actor, out string response)
    {
        if (_tracks.Count == 0)
        {
            response = EmptyLibraryText();
            return false;
        }

        if (_current != null && State != PlaybackState.Preparing && ElapsedSeconds > RestartThresholdSeconds)
        {
            Start(_current);
            response = $"从头播放：{_current.Title}";
            return true;
        }

        _orderPos = _orderPos <= 0 ? _order.Count - 1 : _orderPos - 1;
        Start(_tracks[_order[_orderPos]]);
        response = $"上一首：{_current!.Title}";
        return true;
    }

    /// <summary>
    /// Jumps within the current track, playing or paused. Seeking past the end finishes the track, so the play
    /// mode picks what comes next.
    /// </summary>
    public bool SeekTo(float seconds, out string response)
    {
        if (_prepared == null || State is not (PlaybackState.Playing or PlaybackState.Paused))
        {
            response = "现在没有在放的曲目。";
            return false;
        }

        float target = Mathf.Clamp(seconds, 0f, DurationSeconds);
        if (!_speaker.Seek(target))
        {
            response = "现在没有在放的曲目。";
            return false;
        }

        response = target >= DurationSeconds ? "已到曲目末尾。" : $"跳到 {TowerPanel.Clock(target)}";
        RaiseChanged();
        return true;
    }

    public bool Stop(Player? actor, out string response)
    {
        StopInternal();
        response = "已停止塔内音乐。";
        RaiseChanged();
        return true;
    }

    public void SetMode(TowerPlayMode mode)
    {
        if (Mode == mode)
        {
            return;
        }

        _store.State.Mode = (int)mode;
        _store.Save();
        RebuildOrder(keepCurrent: true);
        RaiseChanged();
    }

    public TowerPlayMode CycleMode()
    {
        TowerPlayMode next = (TowerPlayMode)(((int)Mode + 1) % 4);
        SetMode(next);
        return next;
    }

    public bool SetPlaylist(string name, out string response)
    {
        if (UsesNetEase)
        {
            int index = Array.FindIndex(_onlinePlaylists, p => string.Equals(p.Option, name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                response = SelectOnline(_onlinePlaylists[index]);
                return true;
            }
        }
        else if (_library.Current.Playlists.FirstOrDefault(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase)) is string local)
        {
            response = SelectLocal(local);
            return true;
        }

        response = PlaylistOptions.Count == 0 ? EmptyLibraryText()
            : $"{SourceName}没有名为「{name}」的歌单。可用：{string.Join("、", PlaylistOptions)}";
        return false;
    }

    public bool CyclePlaylist(out string response)
    {
        if (UsesNetEase)
        {
            if (_onlinePlaylists.Length == 0)
            {
                response = EmptyLibraryText();
                return false;
            }

            int index = Array.FindIndex(_onlinePlaylists, p => p.Id == _selectedOnline?.Id);
            response = SelectOnline(_onlinePlaylists[(index + 1) % _onlinePlaylists.Length]);
            return true;
        }

        var local = _library.Current.Playlists.ToList();
        int current = local.FindIndex(p => string.Equals(p, _store.State.Playlist, StringComparison.OrdinalIgnoreCase));
        response = SelectLocal(local[(current + 1) % local.Count]);
        return true;
    }

    private string SelectLocal(string playlist)
    {
        if (_store.State.Playlist != playlist)
        {
            _store.State.Playlist = playlist;
            LoadPlaylist();
            _store.Save();
            RaiseChanged();
        }

        return $"歌单：{playlist}（{_tracks.Count} 首）";
    }

    public void SetVolumePercent(int percent)
    {
        percent = Mathf.Clamp(percent, 0, 100);
        if (_store.State.VolumePercent == percent)
        {
            return;
        }

        _store.State.VolumePercent = percent;
        _store.Save();
        RaiseChanged();
    }

    public static string ModeName(TowerPlayMode mode) => mode switch
    {
        TowerPlayMode.LoopOne => "单曲循环",
        TowerPlayMode.Shuffle => "随机播放",
        TowerPlayMode.Sequential => "顺序播放",
        _ => "列表循环",
    };

    private bool PlayFromCursor(out string response)
    {
        if (_playlistLoad == PlaylistLoad.Failed && _selectedOnline is OnlinePlaylist selected)
        {
            LoadOnlineTracks(selected);
            RaiseChanged();
            response = "正在重新载入网易云歌单…";
            return true;
        }

        if (_tracks.Count == 0)
        {
            response = EmptyLibraryText();
            return false;
        }

        int index = IndexOfPath(UsesNetEase ? _onlineLastTrack : _store.State.LastTrack);
        if (index < 0)
        {
            index = _order.Count > 0 ? _order[0] : 0;
        }

        return PlayIndex(index, null, out response);
    }

    private void OnScanned(LibrarySnapshot snapshot)
    {
        if (!_enabled)
        {
            return;
        }

        if (!snapshot.Playlists.Contains(_store.State.Playlist, StringComparer.OrdinalIgnoreCase))
        {
            _store.State.Playlist = LibrarySnapshot.AllPlaylist;
        }

        if (!UsesNetEase) LoadPlaylist();
        RaiseChanged();
    }

    private void LoadPlaylist() => ReplaceTracks(_library.Current.TracksIn(_store.State.Playlist));

    private void ReplaceTracks(IReadOnlyList<LibraryTrack> tracks)
    {
        if (_current is LibraryTrack current)
        {
            var replacement = tracks.FirstOrDefault(t => t.HasSameIdentity(current));
            if (replacement == null) StopInternal();
            else _current = replacement;
        }

        PublishTracks(tracks);
    }

    private void PublishTracks(IReadOnlyList<LibraryTrack> tracks)
    {
        _tracks = tracks;
        TrackListVersion++;
        ResetFailures();
        RebuildOrder(keepCurrent: true);
    }

    private void RebuildOrder(bool keepCurrent)
    {
        _order = Enumerable.Range(0, _tracks.Count).ToList();
        if (Mode == TowerPlayMode.Shuffle)
        {
            Shuffle(_order);
        }

        int current = keepCurrent && _current != null ? IndexOfPath(_current.Path) : -1;
        if (current >= 0 && Mode == TowerPlayMode.Shuffle)
        {
            // The playing track goes first, so "next" never repeats it within the round of the shuffle.
            _order.Remove(current);
            _order.Insert(0, current);
        }

        _orderPos = current >= 0 ? _order.IndexOf(current) : -1;
    }

    private void Shuffle(List<int> list)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = _random.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    private void Advance(bool automatic)
    {
        if (_tracks.Count == 0)
        {
            StopInternal();
            RaiseChanged();
            return;
        }

        if (automatic && Mode == TowerPlayMode.LoopOne && _current != null)
        {
            Start(_current);
            return;
        }

        int next = _orderPos + 1;
        if (next >= _order.Count)
        {
            if (automatic && Mode == TowerPlayMode.Sequential)
            {
                StopInternal();
                RaiseChanged();
                return;
            }

            if (Mode == TowerPlayMode.Shuffle)
            {
                int last = _order.Count > 0 && _orderPos >= 0 ? _order[_orderPos] : -1;
                Shuffle(_order);
                if (_order.Count > 1 && _order[0] == last)
                {
                    (_order[0], _order[_order.Count - 1]) = (_order[_order.Count - 1], _order[0]);
                }
            }

            next = 0;
        }

        _orderPos = next;
        Start(_tracks[_order[next]]);
    }

    private int PeekNextIndex()
    {
        if (_tracks.Count == 0)
        {
            return -1;
        }

        if (Mode == TowerPlayMode.LoopOne)
        {
            return -1;
        }

        int next = _orderPos + 1;
        return next < _order.Count ? _order[next] : (Mode == TowerPlayMode.Sequential || Mode == TowerPlayMode.Shuffle ? -1 : _order[0]);
    }

    private void Start(LibraryTrack track)
    {
        if (!_retrying)
        {
            ResetFailures();
        }

        CancelPending();
        _speaker.Stop();
        _current = track;
        _prepared = null;
        _prefetched = false;
        _playbackProblem = null;

        TrackSource? local = null;
        if (track.IsOnline)
        {
            _onlineLastTrack = track.Path;
            if (_online == null || !UsesNetEase || _playlistLoad != PlaylistLoad.Ready
                || track.Session != _onlineSession || track.PlaylistId != _selectedOnline?.Id)
            {
                OnTrackFailed(track);
                return;
            }
        }
        else
        {
            _store.State.LastTrack = track.Path;
            _store.Save();
            if (!TrackSourceParser.TryParse(track.Path, null, out local, out _))
            {
                Logger.Warn($"[SurfaceJukebox] Tower track is gone or unsupported: {track.Path}");
                OnTrackFailed(track);
                return;
            }
        }

        State = PlaybackState.Preparing;
        int generation = _generation;
        CancellationToken token = _cts!.Token;
        RaiseChanged();
        _ = Task.Run(async () =>
        {
            try
            {
                // Resolve before touching the decoder cache, including replays/restarts of the same track.
                TrackSource source = track.IsOnline ? await _online!.ResolveAsync(track, token).ConfigureAwait(false) : local!;
                token.ThrowIfCancellationRequested();
                PreparedTrack prepared = await _decoder.PrepareAsync(source.WithTitle(track.Title), token).ConfigureAwait(false);
                string pcmPath = prepared.PcmPath;
                TrackInfo info = prepared.Info;
                float duration = prepared.DurationSeconds;
                _dispatcher.Enqueue(() => BeginPlayback(pcmPath, info, duration, generation));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                string warning = track.IsOnline ? "Could not prepare a NetEase track."
                    : $"Tower track failed to decode ({track.Path}): {ex.GetBaseException().Message}";
                _dispatcher.Enqueue(() =>
                {
                    if (generation != _generation) return;
                    if (ex is NeteaseSessionExpiredException)
                    {
                        OnOnlineSessionExpired();
                        return;
                    }

                    Logger.Warn("[SurfaceJukebox] " + warning);
                    OnTrackFailed(track);
                });
            }
        }, token);
    }

    private void BeginPlayback(string pcmPath, TrackInfo info, float duration, int generation)
    {
        if (generation != _generation || !_enabled)
        {
            return;
        }

        if (!_speaker.EnsureSpawned() || !_speaker.Play(pcmPath))
        {
            if (_current != null)
            {
                OnTrackFailed(_current);
            }
            else
            {
                State = PlaybackState.Stopped;
                RaiseChanged();
            }

            return;
        }

        _prepared = (info, duration);
        ResetFailures();
        State = PlaybackState.Playing;
        RaiseChanged();
    }

    /// <summary>
    /// A missing or undecodable file moves on to the next track on the next update, one advance per update,
    /// until every track in the playlist has failed (a reshuffle may revisit one, so attempts are capped too).
    /// </summary>
    private void OnTrackFailed(LibraryTrack track)
    {
        State = PlaybackState.Stopped;
        if (track.IsOnline)
        {
            _playbackProblem = "云曲目播放失败 · 按播放重试";
            RaiseChanged();
            return;
        }

        RaiseChanged();
        if (IndexOfPath(track.Path) >= 0)
        {
            _failed.Add(track.Path);
        }

        if (Mode == TowerPlayMode.LoopOne || _failed.Count >= _tracks.Count || ++_failAttempts >= _tracks.Count * 2)
        {
            ResetFailures();
            return;
        }

        _retryGeneration = _generation;
    }

    private void ResetFailures()
    {
        _failed.Clear();
        _failAttempts = 0;
        _retryGeneration = -1;
    }

    private void StopInternal(bool rearm = true)
    {
        ResetFailures();
        CancelPending(rearm);
        _speaker.Stop();
        _prepared = null;
        _current = null;
        _playbackProblem = null;
        State = PlaybackState.Stopped;
    }

    private void CancelPending(bool rearm = true)
    {
        _generation++;
        CancelRequest(ref _cts);
        if (rearm) _cts = new CancellationTokenSource();
    }

    private void OnUpdate()
    {
        PollOnline(Time.realtimeSinceStartup);
        if (_speaker.IsStale)
        {
            // A round restart reloads the map and takes every toy with it; start the party from the top.
            _speaker.Destroy();
            StopInternal();
            RaiseChanged();
            return;
        }

        if (_retryGeneration >= 0)
        {
            int generation = _retryGeneration;
            _retryGeneration = -1;
            if (generation == _generation && State == PlaybackState.Stopped)
            {
                _retrying = true;
                try
                {
                    Advance(automatic: true);
                }
                finally
                {
                    _retrying = false;
                }
            }
        }

        if (State != PlaybackState.Playing || _prepared == null)
        {
            return;
        }

        if (!_speaker.IsPlaying && !_speaker.IsPaused)
        {
            Advance(automatic: true);
            return;
        }

        if (!_prefetched && _speaker.RemainingSeconds < Mathf.Max(5f, _config.PrefetchSeconds))
        {
            _prefetched = true;
            int next = PeekNextIndex();
            if (next >= 0 && !_tracks[next].IsOnline && TrackSourceParser.TryParse(_tracks[next].Path, null, out TrackSource source, out _))
            {
                CancellationToken token = _cts!.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _decoder.WarmAsync(source, token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The real start reports a failure; prefetch is only a head start.
                    }
                }, token);
            }
        }
    }

    private int IndexOfPath(string path)
    {
        for (int i = 0; i < _tracks.Count; i++)
        {
            if (string.Equals(_tracks[i].Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Folder names only: full paths do not fit a notice. `gmp tower status` lists the full paths.</summary>
    private string EmptyLibraryText()
        => UsesNetEase ? PlaylistStatus ?? "没有可播放的网易云曲目。" : $"曲库是空的：把音乐放进服务器的 {string.Join("、", _library.ResolvedFolders().Select(f => System.IO.Path.GetFileName(f.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar))))} 文件夹，再重新扫描。";

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Logger.Error($"[SurfaceJukebox] Tower change handler failed: {ex}");
        }
    }
}
