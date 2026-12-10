using System;
using System.Collections.Generic;
using CentralAuth;
using LabApi.Features.Audio;
using LabApi.Features.Wrappers;
using MEC;
using Mirror;
using UnityEngine;
using VoiceChat.Codec;
using VoiceChat.Codec.Enums;
using VoiceChat.Networking;
using Logger = LabApi.Features.Console.Logger;

namespace SurfaceJukebox.Services;

/// <summary>
/// One controller id, one clip streamed from its PCM cache file, a different gain per listener. Every frame the ready clients are grouped
/// by their effective gain at 10% resolution (the slider is finer, but the difference is inaudible and
/// this caps the work at ten encodes); the frame is scaled and Opus-encoded once per group with
/// that group's own encoder (Opus is stateful, so a gain keeps its encoder for the whole clip) and the
/// packet is sent only to that group. Listeners with gain 0 receive nothing. Timing mirrors LabAPI's
/// <see cref="AudioTransmitter"/>: <c>.references/LabAPI/LabApi/Features/Audio/AudioTransmitter.cs</c>.
/// </summary>
internal sealed class PerListenerTransmitter
{
    /// <summary>The client plays speaker audio 3 dB quiet; LabAPI applies the same correction.</summary>
    private const float GainCorrectionFactor = 1.41421356237f;

    private readonly byte _controllerId;
    private readonly Func<Player, float> _gainOf;
    private readonly float[] _frame = new float[AudioTransmitter.FrameSize];
    private readonly float[] _scaled = new float[AudioTransmitter.FrameSize];
    private readonly byte[] _encoded = new byte[AudioTransmitter.MaxEncodedSize];
    private readonly Dictionary<int, OpusEncoder> _encoders = new();
    private readonly Dictionary<int, List<ReferenceHub>> _groups = new();
    private CoroutineHandle _update;
    private double _targetTime;
    private PcmFileReader? _reader;

    public PerListenerTransmitter(byte controllerId, Func<Player, float> gainOf)
    {
        _controllerId = controllerId;
        _gainOf = gainOf;
    }

    public bool IsPlaying => _update.IsRunning && !IsPaused;

    public bool IsPaused => _update.IsAliveAndPaused;

    public float RemainingSeconds => _reader == null ? 0f : Mathf.Max(0f, (_reader.SampleCount - _reader.Position) / (float)AudioTransmitter.SampleRate);

    public float ElapsedSeconds => _reader == null ? 0f : _reader.Position / (float)AudioTransmitter.SampleRate;

    /// <summary>Loudness and beats of what is being sent; lights in the tower follow it.</summary>
    public AudioPulse Pulse { get; } = new();

    /// <summary>Distinct gains that were encoded for the last frame; a cost indicator for status output.</summary>
    public int ActiveEncoders => _encoders.Count;

    /// <summary>Starts streaming the file. Returns false when it cannot be opened or is empty.</summary>
    public bool Play(string pcmPath)
    {
        Stop();
        try
        {
            _reader = new PcmFileReader(pcmPath, AudioTransmitter.FrameSize);
        }
        catch (Exception ex)
        {
            Logger.Warn($"[SurfaceJukebox] Could not open decoded audio '{pcmPath}': {ex.GetBaseException().Message}");
            _reader = null;
            return false;
        }

        if (_reader.SampleCount == 0)
        {
            Stop();
            return false;
        }

        Pulse.Reset();
        _update = Timing.RunCoroutine(Transmit(), Segment.Update);
        return true;
    }

    public void Pause()
    {
        _update.IsAliveAndPaused = true;
    }

    public void Resume()
    {
        _update.IsAliveAndPaused = false;
        _targetTime = NetworkTime.time;
    }

    /// <summary>Continues from <paramref name="seconds"/> into the track, playing or paused. Past the end finishes it.</summary>
    public bool Seek(float seconds)
    {
        // Once the stream has finished, the jukebox is about to move on; a seek then would only claim to work.
        if (_reader == null || !_update.IsRunning)
        {
            return false;
        }

        _reader.Seek((long)(Mathf.Max(0f, seconds) * AudioTransmitter.SampleRate));
        return true;
    }

    public void Stop()
    {
        Timing.KillCoroutines(_update);
        _reader?.Dispose();
        _reader = null;
        Pulse.Reset();
        foreach (OpusEncoder encoder in _encoders.Values)
        {
            encoder.Dispose();
        }

        _encoders.Clear();
        _groups.Clear();
    }

    private IEnumerator<float> Transmit()
    {
        _targetTime = NetworkTime.time;
        while (_reader != null && !_reader.AtEnd)
        {
            try
            {
                while (_targetTime < NetworkTime.time && _reader != null && !_reader.AtEnd)
                {
                    _reader.ReadFrame(_frame);
                    Pulse.Feed(_frame);
                    SendFrame();
                    _targetTime += AudioTransmitter.FramePeriod;
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"[SurfaceJukebox] Audio transmit failed: {ex}");
                _reader?.Dispose();
                _reader = null;
                yield break;
            }

            yield return Timing.WaitForOneFrame;
        }
    }

    private void SendFrame()
    {
        foreach (List<ReferenceHub> group in _groups.Values)
        {
            group.Clear();
        }

        foreach (ReferenceHub hub in ReferenceHub.AllHubs)
        {
            if (hub.Mode != ClientInstanceMode.ReadyClient || hub.connectionToClient == null)
            {
                continue;
            }

            Player? player = Player.Get(hub);
            if (player == null)
            {
                continue;
            }

            float gain;
            try
            {
                gain = _gainOf(player);
            }
            catch
            {
                continue;
            }

            if (float.IsNaN(gain) || gain <= 0f)
            {
                continue;
            }

            int key = Mathf.Clamp(Mathf.RoundToInt(gain * 10f), 0, 10);
            if (key == 0)
            {
                continue;
            }

            if (!_groups.TryGetValue(key, out List<ReferenceHub> group))
            {
                group = new List<ReferenceHub>();
                _groups[key] = group;
            }

            group.Add(hub);
        }

        foreach (KeyValuePair<int, List<ReferenceHub>> pair in _groups)
        {
            if (pair.Value.Count == 0)
            {
                continue;
            }

            float gain = pair.Key / 10f * GainCorrectionFactor;
            for (int i = 0; i < _frame.Length; i++)
            {
                _scaled[i] = Mathf.Clamp(_frame[i] * gain, -1f, 1f);
            }

            if (!_encoders.TryGetValue(pair.Key, out OpusEncoder encoder))
            {
                encoder = new OpusEncoder(OpusApplicationType.Audio);
                _encoders[pair.Key] = encoder;
            }

            int length = encoder.Encode(_scaled, _encoded, AudioTransmitter.FrameSize);
            if (length <= 2)
            {
                continue;
            }

            AudioMessage message = new(_controllerId, _encoded, length);
            foreach (ReferenceHub hub in pair.Value)
            {
                hub.connectionToClient.Send(message);
            }
        }
    }
}
