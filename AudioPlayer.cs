using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace IndicF5.Net;

/// <summary>
/// Thread-safe WaveOut playback helper using 16-bit PCM downconversion and generation-guarded stop callbacks.
/// </summary>
public sealed class AudioPlayer : IDisposable
{
    private readonly object _gate = new();
    private WaveOut? _waveOut;
    private AudioFileReader? _reader;
    private EventHandler<StoppedEventArgs>? _stoppedHandler;

    public event Action<bool>? PlaybackEnded;

    public bool IsLoaded
    {
        get
        {
            lock (_gate)
                return _waveOut != null && _reader != null;
        }
    }

    public PlaybackState State
    {
        get
        {
            lock (_gate)
                return _waveOut?.PlaybackState ?? PlaybackState.Stopped;
        }
    }

    public TimeSpan CurrentTime
    {
        get
        {
            lock (_gate)
                return _reader?.CurrentTime ?? TimeSpan.Zero;
        }
    }

    public TimeSpan TotalTime
    {
        get
        {
            lock (_gate)
                return _reader?.TotalTime ?? TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Toggle between playing, paused, and starting fresh playback from <paramref name="filePath"/>.
    /// Returns true if audio is now playing, false if paused.
    /// </summary>
    public bool TogglePlayPause(string filePath, double? startAtSeconds = null)
    {
        lock (_gate)
        {
            if (_waveOut != null)
            {
                if (_waveOut.PlaybackState == PlaybackState.Playing)
                {
                    _waveOut.Pause();
                    return false;
                }
                if (_waveOut.PlaybackState == PlaybackState.Paused)
                {
                    _waveOut.Play();
                    return true;
                }
            }
        }

        Stop();

        AudioFileReader? reader = null;
        WaveOut? waveOut = null;
        try
        {
            reader = new AudioFileReader(filePath);
            if (startAtSeconds is > 0 && reader.TotalTime.TotalSeconds > 0.05)
            {
                double clamped = Math.Clamp(startAtSeconds.Value, 0, Math.Max(0, reader.TotalTime.TotalSeconds - 0.01));
                reader.CurrentTime = TimeSpan.FromSeconds(clamped);
            }

            var waveProvider = new SampleToWaveProvider16(reader);
            waveOut = new WaveOut();

            EventHandler<StoppedEventArgs> handler = (_, _) =>
            {
                bool reachedEnd = false;
                (WaveOut? Out, AudioFileReader? Reader, EventHandler<StoppedEventArgs>? Handler)? toDispose = null;

                lock (_gate)
                {
                    if (ReferenceEquals(_waveOut, waveOut))
                    {
                        reachedEnd = reader.Position >= reader.Length;
                        toDispose = DetachLocked();
                    }
                }

                if (toDispose is { } resources)
                {
                    DisposeResources(resources.Out, resources.Reader, resources.Handler);
                    PlaybackEnded?.Invoke(reachedEnd);
                }
            };

            lock (_gate)
            {
                _reader = reader;
                _waveOut = waveOut;
                _stoppedHandler = handler;
            }

            waveOut.PlaybackStopped += handler;
            waveOut.Init(waveProvider);
            waveOut.Play();
            return true;
        }
        catch
        {
            bool attached;
            lock (_gate)
                attached = ReferenceEquals(_waveOut, waveOut);

            if (attached)
            {
                Stop();
            }
            else
            {
                waveOut?.Dispose();
                reader?.Dispose();
            }
            throw;
        }
    }

    public void Seek(double seconds)
    {
        lock (_gate)
        {
            if (_reader == null)
                return;
            double clamped = Math.Clamp(seconds, 0, _reader.TotalTime.TotalSeconds);
            _reader.CurrentTime = TimeSpan.FromSeconds(clamped);
        }
    }

    public void Stop()
    {
        (WaveOut? Out, AudioFileReader? Reader, EventHandler<StoppedEventArgs>? Handler) resources;
        lock (_gate)
            resources = DetachLocked();

        DisposeResources(resources.Out, resources.Reader, resources.Handler);
    }

    private (WaveOut? Out, AudioFileReader? Reader, EventHandler<StoppedEventArgs>? Handler) DetachLocked()
    {
        var resources = (_waveOut, _reader, _stoppedHandler);
        _waveOut = null;
        _reader = null;
        _stoppedHandler = null;
        return resources;
    }

    private static void DisposeResources(
        WaveOut? waveOut,
        AudioFileReader? reader,
        EventHandler<StoppedEventArgs>? handler)
    {
        if (waveOut != null)
        {
            if (handler != null)
                waveOut.PlaybackStopped -= handler;
            try
            {
                waveOut.Stop();
            }
            catch
            {
            }
            waveOut.Dispose();
        }
        reader?.Dispose();
    }

    public void Dispose() => Stop();
}
