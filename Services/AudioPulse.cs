using UnityEngine;

namespace SurfaceJukebox.Services;

/// <summary>
/// Loudness and beats of the audio a speaker is sending, measured from the PCM frames as they go out, so
/// lights can follow the music. Beats are bass onsets: low-passed energy jumping well above its recent
/// average. Everything runs on the main thread inside the transmit loop and costs one pass over each frame.
/// </summary>
internal sealed class AudioPulse
{
    // Frames are 10 ms (480 samples at 48 kHz).
    private const float BassCoefficient = 0.02f; // one-pole low-pass, about 150 Hz
    private const float AverageRate = 0.015f; // about 0.7 s of bass history
    private const float BeatRatio = 1.45f;
    private const float BeatFloor = 2e-5f;
    private const int MinBeatFrames = 26; // at most about 230 beats a minute

    private float _bass;
    private float _average;
    private float _previous;
    private float _peak;
    private int _sinceBeat;

    /// <summary>Loudness 0-1 relative to the loudest part heard recently; falls off smoothly.</summary>
    public float Level { get; private set; }

    /// <summary>Counts beats since the track started; consumers compare it with the value they last saw.</summary>
    public int Beats { get; private set; }

    /// <summary>How far the last beat rose above the recent average (1.45 and up).</summary>
    public float LastBeatStrength { get; private set; }

    /// <summary>Smoothed seconds between beats, or 0 before there is a steady beat.</summary>
    public float BeatSeconds { get; private set; }

    public void Reset()
    {
        _bass = _average = _previous = _peak = 0f;
        _sinceBeat = 0;
        Level = 0f;
        LastBeatStrength = 0f;
        BeatSeconds = 0f;
    }

    public void Feed(float[] frame)
    {
        float bassEnergy = 0f;
        float energy = 0f;
        for (int i = 0; i < frame.Length; i++)
        {
            float x = frame[i];
            _bass += BassCoefficient * (x - _bass);
            bassEnergy += _bass * _bass;
            energy += x * x;
        }

        bassEnergy /= frame.Length;
        float rms = Mathf.Sqrt(energy / frame.Length);

        _sinceBeat++;
        if (_average <= 0f)
        {
            _average = bassEnergy;
        }
        else if (bassEnergy > _average * BeatRatio && bassEnergy > BeatFloor && bassEnergy > _previous && _sinceBeat >= MinBeatFrames)
        {
            float interval = _sinceBeat * 0.01f;
            if (interval < 1.5f)
            {
                BeatSeconds = BeatSeconds <= 0f ? interval : Mathf.Lerp(BeatSeconds, interval, 0.25f);
            }

            LastBeatStrength = bassEnergy / _average;
            _sinceBeat = 0;
            Beats++;
        }

        _average += (bassEnergy - _average) * AverageRate;
        _previous = bassEnergy;

        // Slow automatic gain: the loudest recent frame is 1.
        _peak = Mathf.Max(rms, _peak * 0.9995f, 0.02f);
        float target = Mathf.Clamp01(rms / _peak);
        Level = target > Level ? target : Level * 0.9f + target * 0.1f;
    }
}
