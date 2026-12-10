using System;
using System.Collections.Generic;
using System.Text;
using SurfaceJukebox.Config;
using SurfaceJukebox.Models;
using LabApi.Features.Wrappers;
using Mirror;
using UnityEngine;

namespace SurfaceJukebox.Tower;

/// <summary>
/// The wall-mounted player: a now-playing card on the left, the playlist on the right (aim at a row and
/// press E to play it) and a row of transport buttons. Only the text that changes is re-sent: the progress
/// line through a one-element argument list at 1 Hz while someone is in the tower, everything else on change.
/// </summary>
internal sealed class TowerPanel
{
    public const int RowsPerPage = 8;

    /// <summary>Widest notice line in em; at the default notice size that is well inside a 16:9 screen.</summary>
    private const float NoticeEm = 40f;

    // Layout in metres; origin is the centre of the back face on the wall, the front faces local -Z.
    private const float Width = 2.4f;
    private const float Height = 1.36f;
    private const float FaceZ = -0.075f;
    private const float LeftX = -0.585f;
    private const float LeftWidth = 0.98f;
    private const float RightX = 0.535f;
    private const float RightWidth = 1.1f;
    private const float RowTop = 0.44f;
    private const float RowPitch = 0.085f;
    private const float ButtonY = -0.46f;

    private static readonly Color Body = new(0.045f, 0.045f, 0.055f);
    private static readonly Color Screen = new(0.012f, 0.016f, 0.03f);
    private static readonly Color Key = new(0.09f, 0.1f, 0.13f);
    private static readonly Color KeyAccent = new(0.85f, 0.12f, 0.42f);

    private readonly StationLayout _config;
    private readonly ToyBag _bag;
    private readonly ToyBag _rowButtons;
    private TowerPanelActions? _actions;
    private readonly string _heading;
    private readonly TextToy?[] _rows = new TextToy?[RowsPerPage];
    private TextToy? _title;
    private TextToy? _subtitle;
    private TextToy? _progress;
    private TextToy? _status;
    private TextToy? _toast;
    private TextToy? _listHeader;
    private TextToy? _playLabel;
    private TextToy? _modeLabel;
    private TextToy? _sourceLabel;
    private string _lastProgress = string.Empty;
    private int? _renderedListVersion;
    private object? _rowBinding;
    private int _renderedPageStart;

    public TowerPanel(StationLayout config, TowerAudience audience, string heading = "管理塔点唱机")
    {
        _config = config;
        _heading = heading;
        _bag = new ToyBag { Audience = audience };
        _rowButtons = new ToyBag { Audience = audience };
    }

    public bool IsSpawned => _bag.IsSpawned;

    public bool IsStale => _bag.IsStale || _rowButtons.IsStale;

    /// <summary>First playlist index shown on the page.</summary>
    public int PageStart { get; set; }

    public void Build(TowerPanelActions actions)
    {
        Clear();
        if (!NetworkServer.active)
        {
            return;
        }

        _actions = actions;
        _rowButtons.Origin = _bag.Origin = _config.Panel.Position;
        _rowButtons.Rotation = _bag.Rotation = Quaternion.Euler(_config.Panel.Rotation);
        _rowButtons.Scale = _bag.Scale = Mathf.Clamp(_config.Panel.Scale, 0.5f, 2f);

        // Housing, glow strips, screen and the divider between the two halves.
        _bag.Box(new Vector3(0f, 0f, -0.03f), new Vector3(Width, Height, 0.06f), Body, collidable: true);
        _bag.Box(new Vector3(0f, Height / 2f - 0.025f, -0.065f), new Vector3(Width - 0.1f, 0.018f, 0.01f), new Color(1.8f, 0.25f, 1.1f));
        _bag.Box(new Vector3(0f, -Height / 2f + 0.025f, -0.065f), new Vector3(Width - 0.1f, 0.018f, 0.01f), new Color(0.2f, 1.1f, 1.8f));
        _bag.Box(new Vector3(0f, 0.17f, -0.065f), new Vector3(Width - 0.12f, 0.86f, 0.01f), Screen);
        _bag.Box(new Vector3(-0.05f, 0.17f, -0.072f), new Vector3(0.006f, 0.76f, 0.004f), new Color(0.25f, 0.25f, 0.35f));

        // Now playing.
        _bag.Text(new Vector3(LeftX, 0.54f, FaceZ), LeftWidth, 200f, $"<align=left><size=7><color=#FF4FA3>♫</color> <color=#9FA8C8>{_heading}</color></size>");
        _title = _bag.Text(new Vector3(LeftX, 0.41f, FaceZ), LeftWidth, 200f, string.Empty);
        _subtitle = _bag.Text(new Vector3(LeftX, 0.30f, FaceZ), LeftWidth, 200f, string.Empty);
        _progress = _bag.Text(new Vector3(LeftX, 0.16f, FaceZ), LeftWidth, 200f, "<align=left><size=8><color=#C9D1F0>{0}</color></size>", argument: " ");
        _status = _bag.Text(new Vector3(LeftX, 0.03f, FaceZ), LeftWidth, 200f, string.Empty);
        _toast = _bag.Text(new Vector3(LeftX, -0.16f, FaceZ), LeftWidth, 200f, string.Empty);

        // Playlist: a header and eight clickable rows.
        _listHeader = _bag.Text(new Vector3(RightX, 0.54f, FaceZ), RightWidth, 220f, string.Empty);
        for (int i = 0; i < RowsPerPage; i++)
        {
            float y = RowTop - i * RowPitch;
            _rows[i] = _bag.Text(new Vector3(RightX, y, FaceZ), RightWidth, 220f, string.Empty);
        }

        // Thirteen keys share the same panel footprint at every site.
        float x = -1.065f;
        AddKey(ref x, "|◀◀", "上一首", Key, actions.Previous, out _);
        AddKey(ref x, "−5s", "后退", Key, actions.Back, out _);
        AddKey(ref x, "▶", "播放", KeyAccent, actions.PlayPause, out _playLabel);
        AddKey(ref x, "+5s", "快进", Key, actions.Forward, out _);
        AddKey(ref x, "▶▶|", "下一首", Key, actions.Next, out _);
        AddKey(ref x, "■", "停止", Key, actions.Stop, out _);
        x += 0.045f;
        AddKey(ref x, "▲", "上页", Key, actions.PageUp, out _);
        AddKey(ref x, "▼", "下页", Key, actions.PageDown, out _);
        AddKey(ref x, "⇄", "换歌单", Key, actions.Playlist, out _);
        AddKey(ref x, "本地", "换播放源", Key, actions.Source, out _sourceLabel);
        x += 0.045f;
        AddKey(ref x, "🔁", "循环", Key, actions.Mode, out _modeLabel);
        AddKey(ref x, "🔈", "音量−", Key, actions.VolumeDown, out _);
        AddKey(ref x, "🔊", "音量+", Key, actions.VolumeUp, out _);
    }

    public void Clear()
    {
        _rowBinding = null;
        _rowButtons.Clear();
        _bag.Clear();
        _actions = null;
        Array.Clear(_rows, 0, _rows.Length);
        _title = _subtitle = _progress = _status = _toast = _listHeader = _playLabel = _modeLabel = _sourceLabel = null;
        _lastProgress = string.Empty;
        _renderedListVersion = null;
    }

    private void BindRows(TowerJukebox jukebox)
    {
        int version = jukebox.TrackListVersion;
        int page = PageStart;
        if (_actions is not TowerPanelActions actions || (_renderedListVersion == version && _renderedPageStart == page)) return;

        // Recreate the click targets with fresh network identities. Even a delayed click on an old
        // target must not activate a different song now displayed at the same physical position.
        object binding = _rowBinding = new object();
        _rowButtons.Clear();
        for (int i = 0; i < RowsPerPage && page + i < jukebox.Tracks.Count; i++)
        {
            int index = page + i;
            float y = RowTop - i * RowPitch;
            _rowButtons.Button(new Vector3(RightX, y, -0.09f), new Vector3(RightWidth, RowPitch * 0.9f, 0.05f), 0f, player =>
            {
                if (ReferenceEquals(_rowBinding, binding) && version == jukebox.TrackListVersion && page == PageStart)
                    actions.Row(player, index);
            });
        }

        _renderedPageStart = page;
        _renderedListVersion = version;
    }

    /// <summary>Redraws everything except the progress line from the jukebox state.</summary>
    public void Render(TowerJukebox jukebox, string toast)
    {
        if (!_bag.IsSpawned)
        {
            return;
        }

        IReadOnlyList<LibraryTrack> tracks = jukebox.Tracks;
        LibraryTrack? current = jukebox.Current;
        int currentIndex = jukebox.CurrentIndex;

        string title = current != null
            ? Fit(current.Title, 12.5f)
            : tracks.Count == 0 && !jukebox.UsesNetEase ? "曲库是空的" : "未在播放";
        Set(_title, $"<align=left><size=15><b><color=#FFFFFF>{Escape(title)}</color></b></size>");

        string sub = jukebox.PlaybackProblem ?? (currentIndex >= 0
            ? $"歌单「{Fit(jukebox.Playlist, 8f)}」 · 第 {currentIndex + 1} / {tracks.Count} 首"
            : jukebox.UsesNetEase ? (tracks.Count > 0 ? "点右侧曲目播放" : string.Empty)
            : tracks.Count == 0 ? "把音乐放进服务器的 tower-music 文件夹" : "点右侧曲目播放");
        Set(_subtitle, $"<align=left><size=7><color=#{(jukebox.PlaybackProblem != null ? "FFB347" : "8C93B0")}>{Escape(Fit(sub, 20f))}</color></size>");

        string state = jukebox.State switch
        {
            PlaybackState.Playing => "<color=#5CFFB0>▶ 播放中</color>",
            PlaybackState.Paused => "<color=#FFB347>││ 已暂停</color>",
            PlaybackState.Preparing => "<color=#7FDBFF>… 准备中</color>",
            _ => "<color=#8C93B0>■ 已停止</color>",
        };
        Set(_status, $"<align=left><size=8>{state}  <color=#9FA8C8>· {ModeIcon(jukebox.Mode)} {TowerJukebox.ModeName(jukebox.Mode)} · 🔊 {jukebox.Settings.VolumePercent}%</color></size>");
        Set(_toast, toast.Length == 0 ? string.Empty : $"<align=left><size=7><color=#FFD36B>{Escape(Fit(toast, 19f))}</color></size>");

        int pages = Math.Max(1, (tracks.Count + RowsPerPage - 1) / RowsPerPage);
        PageStart = Mathf.Clamp(PageStart, 0, (pages - 1) * RowsPerPage);
        BindRows(jukebox);
        Set(_listHeader, $"<align=left><size=7><color=#9FA8C8>{Escape(Fit(jukebox.Playlist, 17f))} · {tracks.Count} 首</color>  <color=#5B6280>{PageStart / RowsPerPage + 1}/{pages} 页</color></size>");

        for (int i = 0; i < RowsPerPage; i++)
        {
            int index = PageStart + i;
            if (index >= tracks.Count)
            {
                Set(_rows[i], i == 0 && jukebox.PlaylistStatus is string status
                    ? $"<align=left><size=8><color=#9FA8C8>{Escape(status)}</color></size>"
                    : string.Empty);
                continue;
            }

            string number = (index + 1).ToString("00");
            string name = Escape(Fit(tracks[index].Title, 22f));
            Set(_rows[i], index == currentIndex
                ? $"<align=left><size=8><color=#FF4FA3><b>♪ {number}  {name}</b></color></size>"
                : $"<align=left><size=8><color=#5B6280>  {number}</color>  <color=#D7DCF2>{name}</color></size>");
        }

        Set(_playLabel, jukebox.State == PlaybackState.Playing
            ? KeyText("││", "暂停")
            : KeyText("▶", "播放"));
        Set(_sourceLabel, KeyText(jukebox.SourceName, "换播放源", iconSize: 10));
        Set(_modeLabel, KeyText(ModeIcon(jukebox.Mode), ModeShort(jukebox.Mode)));
    }

    /// <summary>Updates the progress line only when its text changes (once a second at most).</summary>
    public void RenderProgress(TowerJukebox jukebox)
    {
        if (_progress == null || _progress.IsDestroyed)
        {
            return;
        }

        string line = ProgressLine(jukebox);
        if (line == _lastProgress)
        {
            return;
        }

        _lastProgress = line;
        if (_progress.Arguments.Count == 0)
        {
            _progress.Arguments.Add(line);
        }
        else
        {
            _progress.Arguments[0] = line;
        }
    }

    /// <summary>Moves the page so the given playlist index is visible.</summary>
    public void Reveal(int index)
    {
        if (index >= 0 && (index < PageStart || index >= PageStart + RowsPerPage))
        {
            PageStart = index / RowsPerPage * RowsPerPage;
        }
    }

    internal static string ProgressLine(TowerJukebox jukebox)
        => ProgressBar(jukebox.Current == null ? 0f : jukebox.DurationSeconds, jukebox.ElapsedSeconds);

    /// <summary>"0:42 ━━━●──── 3:10", or an empty bar when <paramref name="duration"/> is 0.</summary>
    internal static string ProgressBar(float duration, float elapsedSeconds)
    {
        if (duration <= 0f)
        {
            return "0:00 " + new string('─', 18) + " 0:00";
        }

        float elapsed = Mathf.Clamp(elapsedSeconds, 0f, duration);
        const int cells = 18;
        int head = Mathf.Clamp(Mathf.FloorToInt(elapsed / duration * cells), 0, cells - 1);
        StringBuilder bar = new();
        bar.Append(Clock(elapsed)).Append(' ');
        bar.Append("<color=#FF4FA3>").Append('━', head).Append("●</color>");
        bar.Append("<color=#3A4060>").Append('─', cells - 1 - head).Append("</color>");
        bar.Append(' ').Append(Clock(duration));
        return bar.ToString();
    }

    private void AddKey(ref float x, string icon, string caption, Color color, Action<Player> onPressed, out TextToy? label, float holdSeconds = 0f)
    {
        label = AddKey(_bag, x, ButtonY, icon, caption, color, onPressed, holdSeconds, hitWidth: 0.165f);
        x += 0.17f;
    }

    /// <summary>A square wall key centred at (x, y): face, two-line label and an E-press (or hold) target.</summary>
    internal static TextToy AddKey(ToyBag bag, float x, float y, string icon, string caption, Color color, Action<Player> onPressed, float holdSeconds = 0f, float hitWidth = 0.17f)
    {
        bag.Box(new Vector3(x, y, -0.075f), new Vector3(0.15f, 0.15f, 0.03f), color);
        TextToy label = bag.Text(new Vector3(x, y + 0.005f, -0.095f), 0.15f, 40f, KeyText(icon, caption));
        bag.Button(new Vector3(x, y, -0.09f), new Vector3(hitWidth, 0.17f, 0.08f), holdSeconds, onPressed);
        return label;
    }

    internal static string KeyText(string icon, string caption, int iconSize = 13)
        => $"<align=center><line-height=85%><size={iconSize}><color=#FFFFFF>{icon}</color></size>\n<size=7><color=#C9D1F0>{caption}</color></size></line-height>";

    private static string ModeIcon(TowerPlayMode mode) => mode switch
    {
        TowerPlayMode.LoopOne => "🔂",
        TowerPlayMode.Shuffle => "🔀",
        TowerPlayMode.Sequential => "→",
        _ => "🔁",
    };

    private static string ModeShort(TowerPlayMode mode) => mode switch
    {
        TowerPlayMode.LoopOne => "单曲",
        TowerPlayMode.Shuffle => "随机",
        TowerPlayMode.Sequential => "顺序",
        _ => "循环",
    };

    internal static string Clock(float seconds)
    {
        int total = Mathf.Max(0, Mathf.FloorToInt(seconds));
        return total >= 3600 ? $"{total / 3600}:{total / 60 % 60:00}:{total % 60:00}" : $"{total / 60}:{total % 60:00}";
    }

    internal static void Set(TextToy? toy, string text)
    {
        if (toy != null && !toy.IsDestroyed && toy.TextFormat != text)
        {
            toy.TextFormat = text;
        }
    }

    /// <summary>Text that never contains TMP tags or format braces, so file names render as typed.</summary>
    internal static string Escape(string text)
        => text.Replace("<", "‹").Replace(">", "›").Replace("{", "(").Replace("}", ")");

    /// <summary>
    /// Notice text: escaped, each line cut to fit the screen. A line wider than the notice region wraps, and the
    /// wrapped line is drawn over the first one.
    /// </summary>
    internal static string NoticeText(string text)
    {
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            lines[i] = Escape(Fit(lines[i], NoticeEm));
        }

        return string.Join("\n", lines);
    }

    /// <summary>Cuts text to a width in em (CJK and full-width count 1, other characters about 0.55).</summary>
    internal static string Fit(string text, float maxEm)
    {
        float width = 0f;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            width += c >= 0x2E80 ? 1f : c == ' ' ? 0.3f : 0.56f;
            if (width > maxEm)
            {
                return text.Substring(0, Math.Max(0, i - 1)).TrimEnd() + "…";
            }
        }

        return text;
    }
}

/// <summary>What each wall control does; supplied by <see cref="TowerRoom"/>.</summary>
internal sealed class TowerPanelActions
{
    public Action<Player> Previous { get; set; } = _ => { };
    public Action<Player> PlayPause { get; set; } = _ => { };
    public Action<Player> Next { get; set; } = _ => { };
    public Action<Player> Stop { get; set; } = _ => { };
    public Action<Player> Back { get; set; } = _ => { };
    public Action<Player> Forward { get; set; } = _ => { };
    public Action<Player> PageUp { get; set; } = _ => { };
    public Action<Player> PageDown { get; set; } = _ => { };
    public Action<Player> Playlist { get; set; } = _ => { };
    public Action<Player> Source { get; set; } = _ => { };
    public Action<Player> Mode { get; set; } = _ => { };
    public Action<Player> VolumeDown { get; set; } = _ => { };
    public Action<Player> VolumeUp { get; set; } = _ => { };
    public Action<Player, int> Row { get; set; } = (_, _) => { };
}
