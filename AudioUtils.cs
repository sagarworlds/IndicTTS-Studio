using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace IndicF5.Net;

/// <summary>
/// Audio I/O utilities for loading, resampling, and converting WAV files.
/// IndicF5 expects 24 kHz mono float32 audio.
/// </summary>
public static class AudioUtils
{
    public const int TargetSampleRate = 24000;
    public const int TargetChannels = 1;

    /// <summary>
    /// Load a WAV file and return mono float32 samples at the target sample rate.
    /// Handles resampling and channel conversion automatically.
    /// </summary>
    public static float[] LoadWav(string path, int targetSampleRate = TargetSampleRate)
    {
        using var reader = new AudioFileReader(path);

        ISampleProvider source = reader;

        // Convert multi-channel audio (stereo or surround) to mono
        if (reader.WaveFormat.Channels == 2)
        {
            source = new StereoToMonoSampleProvider(source)
            {
                LeftVolume = 0.5f,
                RightVolume = 0.5f
            };
        }
        else if (reader.WaveFormat.Channels > 2)
        {
            source = new MultiChannelToMonoSampleProvider(source);
        }

        // Resample if needed
        if (reader.WaveFormat.SampleRate != targetSampleRate)
        {
            var resampler = new WdlResamplingSampleProvider(source, targetSampleRate);
            source = resampler;
        }

        // Read all samples
        var samples = new List<float>();
        var buffer = new float[4096];
        int read;
        while ((read = source.Read(buffer.AsSpan())) > 0)
        {
            for (int i = 0; i < read; i++)
            {
                samples.Add(buffer[i]);
            }
        }

        return samples.ToArray();
    }

    /// <summary>
    /// Trim leading/trailing near-silence, keeping <paramref name="keepSamples"/> of padding on each side.
    /// The threshold is relative to the clip's peak so quiet clips are treated the same as loud ones.
    /// </summary>
    public static float[] TrimSilence(float[] audio, int keepSamples, float relativeThreshold = 0.01f)
    {
        if (audio.Length == 0)
            return audio;

        float peak = 0f;
        for (int i = 0; i < audio.Length; i++)
        {
            float abs = MathF.Abs(audio[i]);
            if (float.IsFinite(abs) && abs > peak)
                peak = abs;
        }

        if (peak == 0f)
            return audio;

        float threshold = Math.Max(peak * relativeThreshold, 0.002f);

        int first = 0;
        while (first < audio.Length && (!float.IsFinite(audio[first]) || MathF.Abs(audio[first]) < threshold))
            first++;

        if (first == audio.Length)
            return audio;

        int last = audio.Length - 1;
        while (last > first && (!float.IsFinite(audio[last]) || MathF.Abs(audio[last]) < threshold))
            last--;

        int start = Math.Max(0, first - keepSamples);
        int end = Math.Min(audio.Length, last + 1 + keepSamples);
        return audio[start..end];
    }

    /// <summary>
    /// Apply a short linear fade-in and fade-out in place to avoid clicks at chunk boundaries.
    /// </summary>
    public static void ApplyFades(float[] audio, int fadeSamples)
    {
        int n = Math.Min(fadeSamples, audio.Length / 2);
        for (int i = 0; i < n; i++)
        {
            float gain = (i + 1f) / (n + 1f);
            audio[i] *= gain;
            audio[audio.Length - 1 - i] *= gain;
        }
    }

    /// <summary>
    /// Normalize float audio to [-1.0, 1.0] range.
    /// </summary>
    public static float[] Normalize(float[] audio)
    {
        if (audio.Length == 0)
            return audio;

        float maxAbs = 0f;
        for (int i = 0; i < audio.Length; i++)
        {
            float abs = MathF.Abs(audio[i]);
            if (abs > maxAbs)
                maxAbs = abs;
        }

        if (maxAbs < 1e-8f)
            return audio;

        var normalized = new float[audio.Length];
        for (int i = 0; i < audio.Length; i++)
        {
            normalized[i] = audio[i] / maxAbs;
        }

        return normalized;
    }

    /// <summary>
    /// Convert float32 samples to int16 samples.
    /// Mirrors the Python: (audio * 32768).astype(np.int16)
    /// </summary>
    public static short[] FloatToInt16(float[] audio)
    {
        var result = new short[audio.Length];
        for (int i = 0; i < audio.Length; i++)
        {
            float sample = Math.Clamp(audio[i], -1.0f, 1.0f);
            result[i] = (short)(sample * 32767f);
        }
        return result;
    }

    /// <summary>
    /// Convert int16 samples to float32 samples.
    /// Mirrors the Python: audio.astype(np.float32) / 32768.0
    /// </summary>
    public static float[] Int16ToFloat(short[] audio)
    {
        var result = new float[audio.Length];
        for (int i = 0; i < audio.Length; i++)
        {
            result[i] = audio[i] / 32768.0f;
        }
        return result;
    }

    private sealed class MultiChannelToMonoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private float[] _sourceBuffer = Array.Empty<float>();

        public WaveFormat WaveFormat { get; }

        public MultiChannelToMonoSampleProvider(ISampleProvider source)
        {
            _source = source;
            _channels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public int Read(Span<float> buffer)
        {
            int required = buffer.Length * _channels;
            if (_sourceBuffer.Length < required)
                _sourceBuffer = new float[required];

            int sourceRead = _source.Read(_sourceBuffer.AsSpan(0, required));
            int framesRead = sourceRead / _channels;
            for (int frame = 0; frame < framesRead; frame++)
            {
                float sum = 0f;
                int baseIdx = frame * _channels;
                for (int ch = 0; ch < _channels; ch++)
                    sum += _sourceBuffer[baseIdx + ch];
                buffer[frame] = sum / _channels;
            }
            return framesRead;
        }
    }
}
