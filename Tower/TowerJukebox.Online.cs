using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SurfaceJukebox.Models;

namespace SurfaceJukebox.Tower;

internal sealed partial class TowerJukebox
{
    private const float OnlinePollSeconds = 10f;
    private readonly NeteaseCatalogClient? _online;
    private CancellationTokenSource? _catalogCts;
    private CancellationTokenSource? _playlistCts;
    private float _nextCatalogPoll;
    private bool _catalogPending;
    private string? _onlineSession;
    private string? _onlineRevision;
    private string? _catalogStatus;
    private OnlinePlaylist[] _onlinePlaylists = [];
    private OnlinePlaylist? _selectedOnline;
    private PlaylistLoad _playlistLoad;
    private string _onlineLastTrack = string.Empty;

    public bool UsesNetEase { get; private set; }

    public string SourceName => UsesNetEase ? "网易云" : "本地";

    public string? CatalogStatus => _catalogStatus;

    public string? PlaylistStatus => !UsesNetEase ? null : _playlistLoad switch
    {
        PlaylistLoad.Loading => "正在载入网易云歌单…",
        PlaylistLoad.Refreshing => "正在刷新网易云歌单…",
        PlaylistLoad.Failed => "歌单载入失败 · 按播放重试",
        PlaylistLoad.Ready when _tracks.Count == 0 => "这份网易云歌单没有曲目",
        PlaylistLoad.None => _catalogStatus,
        _ => null,
    };

    public IReadOnlyList<string> PlaylistOptions => UsesNetEase
        ? _onlinePlaylists.Select(p => p.Option).ToArray()
        : _library.Current.Playlists;

    public string? SelectedPlaylistOption => UsesNetEase ? _selectedOnline?.Option : _store.State.Playlist;

    public bool SetSource(bool netEase, out string response)
    {
        if (UsesNetEase != netEase)
        {
            StopInternal();
            CancelRequest(ref _playlistCts);
            _playlistLoad = PlaylistLoad.None;
            UsesNetEase = netEase;
            if (netEase)
            {
                if (_selectedOnline is OnlinePlaylist playlist) LoadOnlineTracks(playlist);
                else ReplaceTracks([]);
                _nextCatalogPoll = 0f;
            }
            else
            {
                LoadPlaylist();
            }

            RaiseChanged();
        }

        response = $"播放源：{SourceName}" + (PlaylistStatus is string status ? $" · {status}" : string.Empty);
        return true;
    }

    private void EnableOnline()
    {
        _catalogStatus = _online == null ? "网易云未启用" : "正在查找网易云歌单…";
        if (_online == null) return;
        _catalogCts = new CancellationTokenSource();
        _nextCatalogPoll = 0f;
    }

    private void DisableOnline()
    {
        CancelRequest(ref _catalogCts);
        CancelRequest(ref _playlistCts);
        _catalogPending = false;
        _onlineSession = _onlineRevision = _catalogStatus = null;
        _onlinePlaylists = [];
        _selectedOnline = null;
        _playlistLoad = PlaylistLoad.None;
        _onlineLastTrack = string.Empty;
        UsesNetEase = false;
    }

    private void PollOnline(float now)
    {
        if (_online == null || _catalogCts == null || _catalogPending || now < _nextCatalogPoll) return;
        _catalogPending = true;
        _nextCatalogPoll = now + OnlinePollSeconds;
        RunCatalogRequest(_online.ReadPlaylistsAsync, _catalogCts.Token, catalog =>
        {
            _catalogPending = false;
            ApplyCatalog(catalog);
        }, _ =>
        {
            _catalogPending = false;
            ClearCatalog("暂时无法读取网易云歌单");
        });
    }

    private void ApplyCatalog(NeteasePlaylists catalog)
    {
        if (string.IsNullOrEmpty(catalog.Session))
        {
            ClearCatalog("网易云未登录或登录已失效");
            return;
        }

        if (string.IsNullOrEmpty(catalog.Revision))
        {
            ClearCatalog("网易云服务版本过旧，无法读取已选歌单");
            return;
        }

        var options = BuildOnlinePlaylists(catalog.Playlists);
        string? status = options.Length == 0 ? "没有已开放的网易云歌单" : null;
        bool accountChanged = _onlineSession != catalog.Session;
        bool revisionChanged = _onlineRevision != catalog.Revision;
        if (!accountChanged && !revisionChanged && status == _catalogStatus && options.SequenceEqual(_onlinePlaylists)) return;

        string? previous = _selectedOnline?.Id;
        int index = accountChanged ? -1 : Array.FindIndex(options, p => p.Id == previous);
        _catalogStatus = status;
        _onlineSession = catalog.Session;
        _onlineRevision = catalog.Revision;
        _onlinePlaylists = options;
        _selectedOnline = options.Length == 0 ? null : options[Math.Max(0, index)];
        if (index < 0) _onlineLastTrack = string.Empty;

        if (UsesNetEase)
        {
            if (_selectedOnline is not OnlinePlaylist playlist)
            {
                ResetOpenOnlinePlaylist();
            }
            else if (index < 0)
            {
                StopInternal();
                LoadOnlineTracks(playlist);
            }
            else if (revisionChanged)
            {
                LoadOnlineTracks(playlist, refresh: true);
            }
        }

        RaiseChanged();
    }

    private void ClearCatalog(string status)
    {
        if (_onlineSession == null && _catalogStatus == status) return;
        _catalogStatus = status;
        _onlineSession = _onlineRevision = null;
        _onlinePlaylists = [];
        _selectedOnline = null;
        _onlineLastTrack = string.Empty;
        if (UsesNetEase) ResetOpenOnlinePlaylist();
        RaiseChanged();
    }

    private void ResetOpenOnlinePlaylist()
    {
        CancelRequest(ref _playlistCts);
        _playlistLoad = PlaylistLoad.None;
        ReplaceTracks([]);
    }

    private static OnlinePlaylist[] BuildOnlinePlaylists(IReadOnlyDictionary<string, string> playlists)
    {
        var ordered = playlists.OrderBy(p => p.Value, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Key, StringComparer.Ordinal);
        var displayNumbers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var duplicates = new HashSet<string>(playlists.Values.GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key), StringComparer.OrdinalIgnoreCase);
        return ordered.Select(p =>
        {
            string label = "云 · " + p.Value;
            if (duplicates.Contains(p.Value))
            {
                displayNumbers.TryGetValue(p.Value, out int number);
                displayNumbers[p.Value] = ++number;
                label = $"云{number} · {p.Value}";
            }

            return new OnlinePlaylist(p.Key, p.Value, label, $"{label} [{p.Key}]");
        }).ToArray();
    }

    private string SelectOnline(OnlinePlaylist playlist)
    {
        if (_selectedOnline?.Id != playlist.Id)
        {
            StopInternal();
            _onlineLastTrack = string.Empty;
            _selectedOnline = playlist;
            LoadOnlineTracks(playlist);
            RaiseChanged();
        }
        else if (_playlistLoad == PlaylistLoad.Failed)
        {
            LoadOnlineTracks(playlist);
            RaiseChanged();
        }

        return $"歌单：{playlist.Label}" + (PlaylistStatus is string status ? $" · {status}" : string.Empty);
    }

    private void LoadOnlineTracks(OnlinePlaylist playlist, bool refresh = false)
    {
        if (_online == null || _onlineSession == null) return;
        CancelRequest(ref _playlistCts);
        _playlistCts = new CancellationTokenSource();
        string session = _onlineSession;
        _playlistLoad = refresh ? PlaylistLoad.Refreshing : PlaylistLoad.Loading;
        // Hide old rows and cancel pending decodes. Only an already playing/paused track can survive the check.
        PublishTracks([]);
        if (!refresh || State is not (PlaybackState.Playing or PlaybackState.Paused)) StopInternal();
        RunCatalogRequest(token => _online.ReadTracksAsync(session, playlist.Id, playlist.Name, token), _playlistCts.Token, tracks =>
        {
            _playlistLoad = PlaylistLoad.Ready;
            ReplaceTracks(tracks);
            if (IndexOfPath(_onlineLastTrack) < 0) _onlineLastTrack = string.Empty;
            RaiseChanged();
        }, ex =>
        {
            if (ex is NeteaseSessionExpiredException)
            {
                OnOnlineSessionExpired();
                return;
            }

            StopInternal();
            _playlistLoad = PlaylistLoad.Failed;
            RaiseChanged();
        });
    }

    private void OnOnlineSessionExpired()
    {
        // A poll in flight may still hold the just-expired snapshot. Invalidate its queued callback too.
        CancelRequest(ref _catalogCts);
        _catalogCts = new CancellationTokenSource();
        _catalogPending = false;
        _nextCatalogPoll = 0f;
        ClearCatalog("网易云未登录或登录已失效");
    }

    private void RunCatalogRequest<T>(Func<CancellationToken, Task<T>> request, CancellationToken token, Action<T> success, Action<Exception> failure)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // Bound how long a cloud refresh can retain previously validated playback without a reply.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                T result = await request(deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                _dispatcher.Enqueue(() => { if (!token.IsCancellationRequested) success(result); });
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                // Switching playlists, changing accounts and disabling the station invalidate queued results too.
            }
            catch (Exception ex)
            {
                // Provider errors can contain signed URLs or credentials. Do not log their messages.
                _dispatcher.Enqueue(() => { if (!token.IsCancellationRequested) failure(ex); });
            }
        }, token);
    }

    private static void CancelRequest(ref CancellationTokenSource? request)
    {
        var old = request;
        request = null;
        old?.Cancel();
        old?.Dispose();
    }

    private enum PlaylistLoad { None, Loading, Refreshing, Ready, Failed }

    private readonly struct OnlinePlaylist(string id, string name, string label, string option) : IEquatable<OnlinePlaylist>
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public string Label { get; } = label;
        public string Option { get; } = option;

        public bool Equals(OnlinePlaylist other) => Id == other.Id && Name == other.Name && Label == other.Label && Option == other.Option;
    }
}
