using System;
using LabApi.Features.Wrappers;
using Mirror;
using UnityEngine;
using Logger = LabApi.Features.Console.Logger;

namespace SurfaceJukebox.Services;

/// <summary>One native speaker with local audience filtering and an adjustable playback gain.</summary>
internal sealed class MusicSpeaker
{
    private readonly byte _controllerId;
    private readonly Func<Player, bool> _audience;
    private readonly Func<float> _volume;
    private readonly Func<Vector3> _position;
    private readonly float _maxDistance;
    private readonly bool _spatial;
    private SpeakerToy? _toy;
    private PerListenerTransmitter? _transmitter;

    /// <param name="controllerId">Audio controller id; every speaker in the process needs its own.</param>
    /// <param name="audience">Who may receive this channel at all, at the configured panel volume.</param>
    /// <param name="volume">Channel volume 0-1, read every frame.</param>
    /// <param name="position">World position of the speaker.</param>
    public MusicSpeaker(byte controllerId, Func<Player, bool> audience, Func<float> volume, Func<Vector3> position, float maxDistance, bool spatial = false)
    {
        _controllerId = controllerId;
        _audience = audience;
        _volume = volume;
        _position = position;
        _maxDistance = maxDistance;
        _spatial = spatial;
    }

    /// <summary>True once spawned and then torn down by a map reload, which destroys admin toys.</summary>
    public bool IsStale => _toy != null && _toy.IsDestroyed;

    public bool IsPlaying => _transmitter?.IsPlaying ?? false;

    public bool IsPaused => _transmitter?.IsPaused ?? false;

    public float RemainingSeconds => _transmitter?.RemainingSeconds ?? 0f;

    public float ElapsedSeconds => _transmitter?.ElapsedSeconds ?? 0f;

    public int ActiveEncoders => _transmitter?.ActiveEncoders ?? 0;

    /// <summary>Loudness and beats of the clip being sent; null before the speaker exists.</summary>
    public AudioPulse? Pulse => _transmitter?.Pulse;

    public float MasterVolume => Mathf.Clamp01(_volume());

    public bool EnsureSpawned()
    {
        if (_toy != null && !_toy.IsDestroyed)
        {
            return true;
        }

        Destroy();
        if (!NetworkServer.active)
        {
            return false;
        }

        try
        {
            _toy = SpeakerToy.Create(_position(), networkSpawn: true);
            _toy.ControllerId = _controllerId;
            _toy.IsSpatial = _spatial;
            _toy.Volume = 1f;
            _toy.MinDistance = _spatial ? 1f : 0f;
            _toy.MaxDistance = Mathf.Max(1f, _maxDistance);
            _toy.IsStatic = true;
            _transmitter = new PerListenerTransmitter(_controllerId, GainOf);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            Logger.Warn($"[SurfaceJukebox] Speaker toy prefab is not ready: {ex.Message}");
            Destroy();
            return false;
        }
    }

    /// <summary>The player receives this channel now: in range with volume above zero.</summary>
    public bool Hears(Player player) => _transmitter != null && GainOf(player) > 0f;

    public bool Play(string pcmPath) => _transmitter?.Play(pcmPath) ?? false;

    public void Pause() => _transmitter?.Pause();

    public void Resume() => _transmitter?.Resume();

    public bool Seek(float seconds) => _transmitter?.Seek(seconds) ?? false;

    public void Stop() => _transmitter?.Stop();

    public void Destroy()
    {
        _transmitter?.Stop();
        _transmitter = null;
        try
        {
            if (_toy != null && !_toy.IsDestroyed)
            {
                _toy.Destroy();
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"[SurfaceJukebox] Failed to destroy speaker toy: {ex.GetBaseException().Message}");
        }

        _toy = null;
    }

    private float GainOf(Player player)
    {
        if (!_audience(player))
        {
            return 0f;
        }

        return MasterVolume;
    }
}
