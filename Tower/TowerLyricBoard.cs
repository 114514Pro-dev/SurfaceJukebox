using System;
using SurfaceJukebox.Config;
using SurfaceJukebox.Models;
using LabApi.Features.Wrappers;
using UnityEngine;

namespace SurfaceJukebox.Tower;

internal sealed class TowerLyricBoard
{
    private const float Width = 1.29f;
    private const float Units = 180f;
    private readonly StationLayout _config;
    private readonly bool _snapToBoard;
    private readonly ToyBag _bag;
    private readonly TextToy?[] _rows = new TextToy?[8];
    private readonly string[] _content = new string[8];
    private readonly LyricAppearance _appearance;
    private int _revision = -1;
    private TrackInfo? _track;
    private int _line = -1;
    private int _step = -1;
    private float _nextTick;

    public TowerLyricBoard(StationLayout config, TowerAudience audience, LyricAppearance appearance, bool snapToBoard = true)
    {
        _config = config;
        _snapToBoard = snapToBoard;
        _appearance = appearance;
        _bag = new ToyBag { Audience = audience };
    }

    public void Update(TrackInfo? track, float elapsed, float now)
    {
        if (now < _nextTick) return;
        _nextTick = now + 0.05f;
        if (_bag.IsStale) Clear();
        int line = track?.BoardLineAt(elapsed) ?? -1;
        if (!_appearance.BoardEnabled || track == null || line < 0)
        {
            if (_line >= 0)
            {
                foreach (var row in _rows) TowerPanel.Set(row, string.Empty);
            }
            _line = -1;
            _track = null;
            return;
        }

        if (!_bag.IsSpawned) Build();
        float age = elapsed - track.Lyrics[line].Seconds;
        int step = Mathf.Clamp(Mathf.FloorToInt(age / 0.05f), 0, 5);
        if (_track == track && line == _line && _step == step && _revision == _appearance.Revision) return;
        _revision = _appearance.Revision;
        _track = track;
        _line = line;
        _step = step;
        float eased = 1f - Mathf.Pow(1f - step / 5f, 2f);
        float focus = Mathf.Lerp(9f, 13f, eased);
        float rise = (eased - 1f) * 0.12f * Units / Width;
        var current = track.Lyrics[line];
        string original = current.Text.Length == 0 ? current.Translation : current.Text;
        string translation = current.Text.Length > 0 ? current.Translation.Trim() : string.Empty;
        int originalSplit = WrapAt(original);
        int translationSplit = WrapAt(translation);
        int currentRows = 1 + (originalSplit < original.Length ? 1 : 0)
            + (translation.Length > 0 ? 1 : 0) + (translationSplit < translation.Length ? 1 : 0);
        int context = _appearance.ContextLines;
        int first = (_rows.Length - currentRows) / 2;
        Array.Clear(_content, 0, _content.Length);
        int next = first;
        WritePair(ref next, original, originalSplit, focus, _appearance.BoardOriginal, rise);
        if (translation.Length > 0)
            WritePair(ref next, translation, translationSplit, 11f, _appearance.BoardTranslation, rise);

        for (int direction = -1; direction <= 1; direction += 2)
        {
            int index = line;
            for (int distance = 1; distance <= context; distance++)
            {
                do { index += direction; }
                while (index >= 0 && index < track.Lyrics.Count && track.Lyrics[index].IsBlank);
                string text = string.Empty;
                if (index >= 0 && index < track.Lyrics.Count)
                {
                    var item = track.Lyrics[index];
                    string value = item.Text.Length > 0 ? item.Text : item.Translation;
                    string tint = "#" + _appearance.BoardContext + (distance == 2 ? "BA" : "FF");
                    text = Ink(value, distance == 1 ? 9f : 8f, tint, distance == 1 ? rise : rise * 0.35f, false);
                }
                _content[direction < 0 ? first - distance : next + distance - 1] = text;
            }
        }
        for (int row = 0; row < _rows.Length; row++)
            TowerPanel.Set(_rows[row], _content[row] ?? string.Empty);
    }

    // Each continuation has its own baseline. TMP must never wrap one cue over its translation.
    private static int WrapAt(string value)
    {
        int split = value.Length;
        if (Cells(value) > 21f)
        {
            float half = Cells(value) / 2f;
            float used = 0;
            int best = 0;
            for (int i = 1; i < value.Length; i++)
            {
                used += value[i - 1] < 128 ? 0.58f : 1f;
                if (char.IsWhiteSpace(value[i]) && used > half * 0.7f) best = i;
                if (used >= half)
                {
                    split = best > 0 ? best : i;
                    if (char.IsLowSurrogate(value[split])) split++;
                    break;
                }
            }
        }
        return split;
    }

    private void WritePair(ref int row, string value, int split, float size, string color, float rise)
    {
        string tint = "#" + color;
        _content[row++] = Ink(value.Substring(0, split).TrimEnd(), size, tint, rise, true);
        if (split < value.Length)
            _content[row++] = Ink(value.Substring(split).TrimStart(), size, tint, rise, true);
    }

    private static float Cells(string value)
    {
        float cells = 0;
        foreach (char c in value) cells += c < 128 ? 0.58f : 1f;
        return cells;
    }

    private void Build()
    {
        _bag.Rotation = Quaternion.Euler(_config.LyricBoardRotation);
        Vector3 forward = _bag.Rotation * Vector3.forward;
        Vector3 face = _config.LyricBoardPosition;
        // Snap the surveyed point to the native writing surface if the map supplies a collider there.
        if (_snapToBoard && Physics.Raycast(face - forward * 0.4f, forward, out RaycastHit hit, 0.8f,
            LayerMask.GetMask("Default"), QueryTriggerInteraction.Ignore) && Vector3.Dot(hit.normal, -forward) > 0.8f)
        {
            face = hit.point;
            _bag.Rotation = Quaternion.LookRotation(-hit.normal, Vector3.up);
        }
        _bag.Origin = face - (_bag.Rotation * Vector3.forward) * 0.018f;
        for (int row = 0; row < _rows.Length; row++)
            _rows[row] = TextAt(0.38f - row * 0.105f);
    }

    private TextToy TextAt(float y) => _bag.Text(new Vector3(0f, y, 0f), Width, Units, string.Empty);

    private static string Ink(string value, float size, string color, float rise, bool bold)
    {
        if (value.Length == 0) return string.Empty;
        float cells = Cells(value);
        // The client CJK fallback advances wider than one nominal em, especially in bold.
        float fitted = Mathf.Min(size, Units * 0.84f / Mathf.Max(1f, cells));
        string escaped = TowerPanel.Escape(value);
        return FormattableString.Invariant($"<align=center><voffset={rise:0.##}><size={fitted:0.##}><nobr><color={color}>{(bold ? "<b>" + escaped + "</b>" : escaped)}</color></nobr></size></voffset>");
    }

    public void Clear()
    {
        _bag.Clear();
        _line = _step = -1;
        _track = null;
    }
}
