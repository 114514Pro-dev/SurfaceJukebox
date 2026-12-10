using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SurfaceJukebox.Models;
using SurfaceJukebox.Services;
using SurfaceJukebox.Utilities;

namespace SurfaceJukebox.Tower;

internal sealed class NeteasePlaylists
{
    public NeteasePlaylists(string session, string revision, IReadOnlyDictionary<string, string> playlists)
    {
        Session = session;
        Revision = revision;
        Playlists = playlists;
    }

    public string Session { get; }
    public string Revision { get; }
    public IReadOnlyDictionary<string, string> Playlists { get; }
}

internal sealed class NeteaseSessionExpiredException : Exception;

/// <summary>The game shares the administrator's loopback login service. Only the resolver receives media URLs.</summary>
internal sealed class NeteaseCatalogClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _listRead = new(1, 1);
    private DateTime _reuseListsUntil;
    private int _listEpoch;
    private int _listInvalidation;
    private NeteasePlaylists _lastLists = SignedOut;
    private static readonly NeteasePlaylists SignedOut = new(string.Empty, string.Empty, new Dictionary<string, string>());

    public NeteaseCatalogClient(string token, int port)
        : this(token, port, new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }) { }

    internal NeteaseCatalogClient(string token, int port, HttpMessageHandler handler)
    {
        _http = new HttpClient(handler)
        {
            BaseAddress = new UriBuilder("http", "127.0.0.1", port, "game/").Uri,
            Timeout = TimeSpan.FromSeconds(180),
            MaxResponseContentBufferSize = 16 * 1024 * 1024,
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public static bool ValidToken(string? value) =>
        value != null && value.Length >= 32 && value.All(c => IsAsciiLetterOrDigit(c) || c == '_' || c == '-');

    private static bool IsAsciiLetterOrDigit(char c) => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    public async Task<NeteasePlaylists> ReadPlaylistsAsync(CancellationToken token)
    {
        // All stations poll the same account. Avoid repeated account requests on each game tick interval.
        await _listRead.WaitAsync(token).ConfigureAwait(false);
        try
        {
            int epoch = Volatile.Read(ref _listInvalidation);
            if (_listEpoch == epoch && DateTime.UtcNow < _reuseListsUntil) return _lastLists;
            _lastLists = await FetchPlaylistsAsync(token).ConfigureAwait(false);
            // Do not reuse a result fetched while a concurrent track/resolve request found expiration.
            _listEpoch = epoch;
            _reuseListsUntil = DateTime.UtcNow.AddSeconds(5);
            return _lastLists;
        }
        finally
        {
            _listRead.Release();
        }
    }

    private async Task<NeteasePlaylists> FetchPlaylistsAsync(CancellationToken token)
    {
        using JsonDocument? data = await GetAsync("playlists", null, token).ConfigureAwait(false);
        return data == null ? SignedOut : ParsePlaylists(data.RootElement);
    }

    internal static NeteasePlaylists ParsePlaylists(JsonElement data)
    {
        string session = data.GetProperty("session").GetString() ?? string.Empty;
        if (session.Length == 0 || session.Length > 128 || !session.All(c => IsAsciiLetterOrDigit(c) || c == '-' || c == '_'))
            throw new InvalidOperationException("网易云登录状态无效。");

        // Older bridges return all account playlists. Only a revisioned allowlist is safe to display.
        string? revision = data.TryGetProperty("revision", out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        var lists = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(revision)) return new NeteasePlaylists(session, string.Empty, lists);
        foreach (JsonElement row in data.GetProperty("playlists").EnumerateArray())
        {
            string id = Id(row);
            lists[id] = Text(row, "name");
        }

        return new NeteasePlaylists(session, revision!, lists);
    }

    public async Task<IReadOnlyList<LibraryTrack>> ReadTracksAsync(string session, string playlistId, string playlistLabel, CancellationToken token)
    {
        using JsonDocument? data = await GetAsync("tracks/" + DecimalId(playlistId), session, token).ConfigureAwait(false);
        if (data == null) throw new NeteaseSessionExpiredException();
        var tracks = new List<LibraryTrack>();
        foreach (JsonElement row in data.RootElement.GetProperty("tracks").EnumerateArray())
        {
            string id = Id(row);
            string name = Text(row, "name");
            string artist = Text(row, "artist");
            string title = artist.Length == 0 ? name : name + " · " + artist;
            tracks.Add(new LibraryTrack($"netease:{playlistId}:{id}", title, playlistLabel, session, playlistId, id));
        }
        return tracks;
    }

    public async Task<TrackSource> ResolveAsync(LibraryTrack track, CancellationToken token)
    {
        if (string.IsNullOrEmpty(track.Session)) throw new InvalidOperationException("网易云登录已失效。");
        using JsonDocument? data = await GetAsync($"resolve/{DecimalId(track.PlaylistId)}/{DecimalId(track.TrackId)}", track.Session, token).ConfigureAwait(false);
        if (data == null) throw new NeteaseSessionExpiredException();
        const string prefix = "/game/audio/";
        string? value = data.RootElement.GetProperty("streamPath").GetString();
        if (value == null || !value.StartsWith(prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(value.Substring(prefix.Length), "D", out Guid ticket)
            || value != prefix + ticket.ToString("D") || value[prefix.Length + 14] != '4'
            || "89ab".IndexOf(value[prefix.Length + 19]) < 0)
            throw new InvalidOperationException("网易云返回的音源地址无效。");
        string input = new Uri(_http.BaseAddress, value).AbsoluteUri;
        return new TrackSource(track.Title, input, "netease-" + HashUtility.Sha256Short(track.Session + ":" + track.TrackId),
            isLocalFile: false, redactLocation: true, info: TrackTags.OnlineLyrics(
                OptionalLyrics(data.RootElement, "lrc"), OptionalLyrics(data.RootElement, "tlyric")));
    }

    private static string? OptionalLyrics(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return null;
        string? text = value.GetString();
        return text?.Length <= 65536 ? text : null;
    }

    private static string Text(JsonElement row, string key)
    {
        string value = row.GetProperty(key).GetString() ?? string.Empty;
        return new string(value.Take(256).Where(c => !char.IsControl(c)).ToArray()).Replace('<', '＜').Replace('>', '＞').Trim();
    }

    private static string Id(JsonElement row) => DecimalId(row.GetProperty("id").GetString());

    private static string DecimalId(string? value)
    {
        if (value == null || value.Length == 0 || value.Length > 32 || value.Any(c => c < '0' || c > '9'))
            throw new InvalidOperationException("网易云歌曲或歌单编号无效。");
        return value;
    }

    private async Task<JsonDocument?> GetAsync(string route, string? session, CancellationToken token)
    {
        for (int retry = 0; ; retry++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, route);
            if (session != null) request.Headers.Add("X-Game-Session", session);
            using HttpResponseMessage reply = await _http.SendAsync(request, token).ConfigureAwait(false);
            if (reply.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (session != null) Interlocked.Increment(ref _listInvalidation);
                return null;
            }
            if (reply.StatusCode == HttpStatusCode.Conflict && retry < 7)
            {
                // The bridge serializes provider requests; several open stations may refresh together.
                await Task.Delay(250 * (1 << Math.Min(retry, 3)), token).ConfigureAwait(false);
                continue;
            }
            if (!reply.IsSuccessStatusCode)
                throw new InvalidOperationException("暂时无法读取网易云歌单或完整音源。");
            return JsonDocument.Parse(await reply.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
    }

    public void Dispose() => _http.Dispose();
}
