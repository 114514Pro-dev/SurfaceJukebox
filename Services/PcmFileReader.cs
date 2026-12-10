using System;
using System.IO;

namespace SurfaceJukebox.Services;

/// <summary>
/// Reads one decoded PCM cache file a frame at a time. The file is opened with delete sharing so cache
/// pruning elsewhere never fails on it; a pruned file stays readable until this reader closes it.
/// </summary>
internal sealed class PcmFileReader : IDisposable
{
    private readonly FileStream _stream;
    private readonly byte[] _bytes;

    public PcmFileReader(string path, int frameSize)
    {
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        _bytes = new byte[frameSize * sizeof(float)];
        SampleCount = _stream.Length / sizeof(float);
    }

    public long SampleCount { get; }

    public long Position { get; private set; }

    public bool AtEnd => Position >= SampleCount;

    /// <summary>Fills <paramref name="frame"/> with the next samples, zero-padding past the end. Returns the real sample count.</summary>
    public int ReadFrame(float[] frame)
    {
        int wanted = (int)Math.Min(frame.Length, SampleCount - Position);
        int bytesWanted = wanted * sizeof(float);
        int read = 0;
        while (read < bytesWanted)
        {
            int n = _stream.Read(_bytes, read, bytesWanted - read);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }

        int samples = read / sizeof(float);
        Buffer.BlockCopy(_bytes, 0, frame, 0, samples * sizeof(float));
        if (samples < frame.Length)
        {
            Array.Clear(frame, samples, frame.Length - samples);
        }

        Position = samples < wanted ? SampleCount : Position + samples;
        return samples;
    }

    /// <summary>Moves the next read to <paramref name="sample"/>, clamped to the file; the end means the track is done.</summary>
    public void Seek(long sample)
    {
        sample = Math.Max(0L, Math.Min(SampleCount, sample));
        _stream.Position = sample * sizeof(float);
        Position = sample;
    }

    public void Dispose() => _stream.Dispose();
}
