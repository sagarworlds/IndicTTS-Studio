using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.Wave;

namespace IndicF5.Net;

public partial class MainWindow : Window
{
    private const double MinReferenceAudioSec = 0.5;
    private const double MaxReferenceAudioSec = 19.0;
    private const double RecommendedMaxReferenceAudioSec = 15.0;
    private const int MaxLogLines = 500;

    private IndicF5Engine? _engine;
    private CancellationTokenSource? _cts;
    private Task? _generationTask;
    private bool _isLoadingModels;
    private bool _closePending;
    private bool _isClosed;
    private float[]? _generatedAudio;
    private int _generatedSampleRate;
    private string? _generatedWavPath;

    private readonly AudioPlayer _genPlayer = new();
    private readonly AudioPlayer _refPlayer = new();
    private DispatcherTimer? _playbackTimer;
    private bool _isUserDragging;
    private bool _isUpdatingSlider;
    private bool _isRefAudioValid;

    public MainWindow()
    {
        InitializeComponent();
        SliderSpeed.ValueChanged += (_, _) =>
            TxtSpeedValue.Text = $"{SliderSpeed.Value:F1}x";

        WireSliderSeeking();
        WireAudioPlayers();

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private void WireSliderSeeking()
    {
        SliderPosition.PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left)
                _isUserDragging = true;
        };
        SliderPosition.PreviewMouseUp += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && _isUserDragging)
                FinishSliderDrag();
        };
        SliderPosition.LostMouseCapture += (_, _) =>
        {
            if (_isUserDragging)
                FinishSliderDrag();
        };
    }

    private void FinishSliderDrag()
    {
        _isUserDragging = false;
        if (_genPlayer.IsLoaded)
            _genPlayer.Seek(SliderPosition.Value);
        TxtPlayPosition.Text = FormatTime(SliderPosition.Value);
    }

    private void WireAudioPlayers()
    {
        _genPlayer.PlaybackEnded += reachedEnd =>
        {
            if (Dispatcher.HasShutdownStarted)
                return;
            Dispatcher.BeginInvoke(() =>
            {
                _playbackTimer?.Stop();
                BtnPlay.Content = "▶";
                if (reachedEnd)
                {
                    SetSliderValueSafely(SliderPosition.Maximum);
                    TxtPlayPosition.Text = TxtPlayDuration.Text;
                }
            });
        };

        _refPlayer.PlaybackEnded += _ =>
        {
            if (Dispatcher.HasShutdownStarted)
                return;
            Dispatcher.BeginInvoke(() => BtnPlayRefAudio.Content = "▶ Play Ref");
        };
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        string? defaultRef = FindExistingFile("my_voice.wav", Path.Combine("..", "IndicF5", "my_voice.wav"));
        if (defaultRef != null)
            TxtRefAudio.Text = defaultRef;
        else
            ValidateReferenceAudio(TxtRefAudio.Text.Trim());

        await LoadModelsAsync();
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_generationTask is { IsCompleted: false })
        {
            e.Cancel = true;
            _closePending = true;
            BtnCancel.IsEnabled = false;
            TxtStatus.Text = "Cancelling generation before closing...";
            _cts?.Cancel();
            return;
        }

        _isClosed = true;
        _playbackTimer?.Stop();
        _genPlayer.Dispose();
        _refPlayer.Dispose();
        DeleteTempWav();
        _engine?.Dispose();
    }

    // ════════════════════════════════════════════════════════════════════════
    //  REFERENCE AUDIO VALIDATION & PLAYBACK
    // ════════════════════════════════════════════════════════════════════════

    private void TxtRefAudio_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        ValidateReferenceAudio(TxtRefAudio.Text.Trim());
    }

    private void ValidateReferenceAudio(string path)
    {
        _refPlayer.Stop();

        if (string.IsNullOrWhiteSpace(path))
        {
            SetRefAudioState(false, "⚠ Please select a reference WAV audio file.", Colors.Orange);
            return;
        }

        string fullPath = ResolvePath(path);
        if (!File.Exists(fullPath))
        {
            SetRefAudioState(false, "✗ File not found. Please browse for a valid WAV file.", Color.FromRgb(255, 107, 107));
            return;
        }

        try
        {
            using var reader = new AudioFileReader(fullPath);
            double durationSec = reader.TotalTime.TotalSeconds;
            int sampleRate = reader.WaveFormat.SampleRate;
            int channels = reader.WaveFormat.Channels;
            string channelStr = channels == 1 ? "Mono" : $"{channels}ch";

            if (durationSec < MinReferenceAudioSec)
            {
                SetRefAudioState(false,
                    $"✗ Audio too short ({durationSec:F2}s). Minimum is {MinReferenceAudioSec:F1}s.",
                    Color.FromRgb(255, 107, 107));
                return;
            }

            if (durationSec > MaxReferenceAudioSec)
            {
                SetRefAudioState(false,
                    $"✗ Audio too long ({durationSec:F1}s). Maximum is {MaxReferenceAudioSec:F0}s (5–12s recommended).",
                    Color.FromRgb(255, 107, 107));
                return;
            }

            string msg = durationSec > RecommendedMaxReferenceAudioSec
                ? $"✓ Valid Audio: {durationSec:F2}s ({sampleRate} Hz, {channelStr}) — 5–12s recommended for speed"
                : $"✓ Valid Audio: {durationSec:F2}s ({sampleRate} Hz, {channelStr})";
            SetRefAudioState(true, msg, Color.FromRgb(107, 203, 119));
        }
        catch (Exception ex)
        {
            SetRefAudioState(false, $"✗ Invalid audio file: {ex.Message}", Color.FromRgb(255, 107, 107));
        }
    }

    private void SetRefAudioState(bool isValid, string message, Color color)
    {
        _isRefAudioValid = isValid;
        if (BtnPlayRefAudio != null)
        {
            bool generating = _generationTask is { IsCompleted: false };
            BtnPlayRefAudio.IsEnabled = isValid && !generating;
            BtnPlayRefAudio.Content = "▶ Play Ref";
        }
        if (TxtRefAudioValidation != null)
        {
            TxtRefAudioValidation.Text = message;
            TxtRefAudioValidation.Foreground = new SolidColorBrush(color);
        }
    }

    private void BtnPlayRefAudio_Click(object sender, RoutedEventArgs e)
    {
        if (!_isRefAudioValid)
            return;

        string fullPath = ResolvePath(TxtRefAudio.Text.Trim());
        if (!File.Exists(fullPath))
        {
            ValidateReferenceAudio(fullPath);
            return;
        }

        if (_refPlayer.State == PlaybackState.Stopped)
            StopGeneratedPlayback();

        try
        {
            bool playing = _refPlayer.TogglePlayPause(fullPath);
            BtnPlayRefAudio.Content = playing ? "⏸ Pause Ref" : "▶ Play Ref";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not play reference audio:\n{ex.Message}", "Playback Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            _refPlayer.Stop();
            BtnPlayRefAudio.Content = "▶ Play Ref";
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  MODEL LOADING
    // ════════════════════════════════════════════════════════════════════════

    private async Task LoadModelsAsync()
    {
        string? modelDir = FindModelsDirectory();
        if (modelDir == null)
        {
            TxtStatus.Text = "⚠ Models directory not found. Place ONNX models in the 'Models' folder.";
            AppendLog("ERROR: Models directory not found.");
            SetStageBadge("NO MODELS", Color.FromRgb(255, 107, 107));
            BtnGenerate.IsEnabled = false;
            return;
        }

        _isLoadingModels = true;
        BtnGenerate.IsEnabled = false;
        BtnClear.IsEnabled = false;
        TxtStatus.Text = "Loading ONNX models (this may take a moment)...";
        SetStageBadge("LOADING", Color.FromRgb(157, 107, 255));

        var progress = new Progress<GenerationProgress>(p =>
        {
            if (_isClosed)
                return;
            AppendLog(p.Message);
            TxtStatus.Text = p.Message;
        });

        try
        {
            var loadedEngine = await Task.Run(() => new IndicF5Engine(modelDir, progress));
            if (_isClosed)
            {
                loadedEngine.Dispose();
                return;
            }

            _engine = loadedEngine;
            TxtSteps.Text = _engine.NumSteps.ToString();
            TxtStatus.Text = "✓ Models loaded — ready to generate speech.";
            SetStageBadge("READY", Color.FromRgb(107, 203, 119));
            BtnGenerate.IsEnabled = true;
        }
        catch (Exception ex)
        {
            if (_isClosed)
                return;
            AppendLog($"ERROR loading models: {ex.Message}");
            TxtStatus.Text = $"✗ Failed to load models: {ex.Message}";
            SetStageBadge("ERROR", Color.FromRgb(255, 107, 107));
            BtnGenerate.IsEnabled = false;
        }
        finally
        {
            _isLoadingModels = false;
            if (!_isClosed)
                BtnClear.IsEnabled = true;
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  GENERATION WITH DETAILED OVERALL PROGRESS
    // ════════════════════════════════════════════════════════════════════════

    private async void BtnGenerate_Click(object sender, RoutedEventArgs e)
    {
        if (_engine == null)
            return;

        string text = TxtInput.Text.Trim();
        string refAudioPath = ResolvePath(TxtRefAudio.Text.Trim());
        string refText = TxtRefText.Text.Trim();

        if (string.IsNullOrEmpty(text))
        {
            MessageBox.Show("Please enter text to synthesize.", "Input Required",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!_isRefAudioValid || !File.Exists(refAudioPath))
        {
            MessageBox.Show("Please select a valid reference audio file (WAV format).",
                "Reference Audio Required", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrEmpty(refText))
        {
            MessageBox.Show("Please enter reference text (the exact transcript spoken in the reference audio).",
                "Reference Text Required", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _engine.Speed = (float)SliderSpeed.Value;

        ResetOutputForNewRun();
        SetGeneratingUI(true);
        ClearLog();

        ProgressBarOverall.Value = 0;
        TxtOverallPercent.Text = "0%";
        TxtBatchStepInfo.Text = "Initializing speech generation pipeline...";
        TxtTimeMetrics.Text = "Elapsed: 0:00";
        SetStageBadge("STARTING", Color.FromRgb(157, 107, 255));

        _cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        var progress = CreateProgressReporter(sw);

        try
        {
            var generationTask = Task.Run(() =>
                _engine.Generate(text, refAudioPath, refText, progress, _cts.Token));
            _generationTask = generationTask;
            float[] audio = await generationTask;
            sw.Stop();

            NormalizeOutputIfNeeded(audio);
            _generatedAudio = audio;
            _generatedSampleRate = _engine.SampleRate;

            string tempPath = Path.Combine(Path.GetTempPath(), $"indicf5_{Guid.NewGuid():N}.wav");
            WavWriter.Save(tempPath, audio, sampleRate: _generatedSampleRate);
            _generatedWavPath = tempPath;

            double durationSec = audio.Length / (double)_generatedSampleRate;
            ProgressBarOverall.Value = 100;
            TxtOverallPercent.Text = "100%";
            SetStageBadge("COMPLETE", Color.FromRgb(107, 203, 119));
            TxtBatchStepInfo.Text = $"✓ Synthesized {durationSec:F2}s of audio in {sw.Elapsed.TotalSeconds:F1}s";
            TxtTimeMetrics.Text = $"Total Time: {FormatTime(sw.Elapsed.TotalSeconds)}";
            TxtStatus.Text = $"✓ Done! {durationSec:F2}s audio generated in {sw.Elapsed.TotalSeconds:F1}s";
            AppendLog($"✓ Generation complete: {durationSec:F2}s audio in {sw.Elapsed.TotalSeconds:F1}s");

            TxtPlayDuration.Text = FormatTime(durationSec);
            SliderPosition.Maximum = Math.Max(durationSec, 0.01);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            SetStageBadge("CANCELLED", Color.FromRgb(255, 107, 107));
            AppendLog("⚠ Generation cancelled by user.");
            TxtStatus.Text = "Generation cancelled.";
            TxtBatchStepInfo.Text = "Synthesis aborted by user.";
        }
        catch (Exception ex)
        {
            sw.Stop();
            SetStageBadge("ERROR", Color.FromRgb(255, 107, 107));
            AppendLog($"ERROR: {ex.Message}");
            TxtStatus.Text = $"✗ Error: {ex.Message}";
            TxtBatchStepInfo.Text = $"Error: {ex.Message}";
            if (!_closePending)
            {
                MessageBox.Show($"Generation failed:\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            _generationTask = null;
            _cts?.Dispose();
            _cts = null;
            SetGeneratingUI(false);

            if (_closePending)
                Close();
        }
    }

    private Progress<GenerationProgress> CreateProgressReporter(Stopwatch sw)
    {
        return new Progress<GenerationProgress>(p =>
        {
            double overallPct = p.OverallPercent;
            ProgressBarOverall.Value = overallPct;
            TxtOverallPercent.Text = $"{overallPct:F0}%";

            double elapsedSec = sw.Elapsed.TotalSeconds;
            string elapsedStr = FormatTime(elapsedSec);
            string timeInfo = $"Elapsed: {elapsedStr}";

            if (overallPct > 5.0 && overallPct < 99.0)
            {
                double totalEstimatedSec = elapsedSec / (overallPct / 100.0);
                double remainingSec = Math.Max(0, totalEstimatedSec - elapsedSec);
                timeInfo = $"Elapsed: {elapsedStr} • ETA: ~{FormatTime(remainingSec)}";
            }

            TxtTimeMetrics.Text = timeInfo;

            switch (p.Stage)
            {
                case "Preprocessing":
                    SetStageBadge("PREPROCESS", Color.FromRgb(255, 179, 71));
                    TxtBatchStepInfo.Text = p.CurrentBatch <= 0
                        ? $"Preparing {p.TotalBatches} batch(es)..."
                        : $"Batch {p.CurrentBatch} of {p.TotalBatches} • Preprocessing audio & text";
                    break;

                case "Diffusion":
                    SetStageBadge($"DIFFUSION {p.CurrentStep + 1}/{p.TotalSteps}", Color.FromRgb(157, 107, 255));
                    TxtBatchStepInfo.Text = $"Batch {p.CurrentBatch} of {p.TotalBatches} • Step {p.CurrentStep + 1} of {p.TotalSteps} ({p.BatchPercent:F0}% of batch)";
                    break;

                case "Decoding":
                    SetStageBadge("DECODING", Color.FromRgb(77, 208, 225));
                    TxtBatchStepInfo.Text = $"Batch {p.CurrentBatch} of {p.TotalBatches} • Vocos neural vocoder decoding";
                    break;

                case "Complete":
                    SetStageBadge("COMPLETE", Color.FromRgb(107, 203, 119));
                    TxtBatchStepInfo.Text = $"Conversion complete ({p.TotalBatches} batches processed)";
                    break;

                default:
                    SetStageBadge(p.Stage.ToUpper(), Color.FromRgb(157, 107, 255));
                    TxtBatchStepInfo.Text = p.Message;
                    break;
            }

            TxtStatus.Text = $"Generating speech... ({overallPct:F0}% overall • {elapsedStr} elapsed)";
            AppendLog(p.Message);
        });
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        BtnCancel.IsEnabled = false;
        _cts?.Cancel();
    }

    private void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        if (_isLoadingModels || _generationTask is { IsCompleted: false })
            return;

        ResetOutputForNewRun();
        TxtInput.Text = "";
        ProgressBarOverall.Value = 0;
        TxtOverallPercent.Text = "0%";
        TxtBatchStepInfo.Text = "Ready to synthesize.";
        TxtTimeMetrics.Text = "";

        ClearLog();
        AppendLog("Session cleared and reset. Ready for new input.");

        if (_engine != null)
        {
            SetStageBadge("READY", Color.FromRgb(107, 203, 119));
            TxtStatus.Text = "Ready — Enter text to begin.";
        }
        else
        {
            SetStageBadge("NO MODELS", Color.FromRgb(255, 107, 107));
            TxtStatus.Text = "⚠ Models not loaded.";
        }

        TxtInput.Focus();
    }

    private void BtnClearText_Click(object sender, RoutedEventArgs e)
    {
        TxtInput.Text = "";
        TxtInput.Focus();
    }

    private void ResetOutputForNewRun()
    {
        StopGeneratedPlayback();
        _refPlayer.Stop();
        BtnPlayRefAudio.Content = "▶ Play Ref";

        _generatedAudio = null;
        DeleteTempWav();

        BtnPlay.IsEnabled = false;
        BtnStop.IsEnabled = false;
        BtnSaveAs.IsEnabled = false;
        SliderPosition.IsEnabled = false;
        SetSliderValueSafely(0);
        TxtPlayPosition.Text = "0:00";
        TxtPlayDuration.Text = "0:00";
    }

    private void DeleteTempWav()
    {
        if (_generatedWavPath == null)
            return;
        try
        {
            if (File.Exists(_generatedWavPath))
                File.Delete(_generatedWavPath);
        }
        catch
        {
        }
        _generatedWavPath = null;
    }

    private void SetGeneratingUI(bool generating)
    {
        BtnGenerate.IsEnabled = !generating && _engine != null;
        BtnCancel.Visibility = generating ? Visibility.Visible : Visibility.Collapsed;
        BtnCancel.IsEnabled = generating;
        BtnClear.IsEnabled = !generating;
        BtnClearText.IsEnabled = !generating;
        BtnBrowseAudio.IsEnabled = !generating;
        BtnPlayRefAudio.IsEnabled = !generating && _isRefAudioValid;

        TxtInput.IsEnabled = !generating;
        TxtRefAudio.IsEnabled = !generating;
        TxtRefText.IsEnabled = !generating;
        SliderSpeed.IsEnabled = !generating;

        bool hasOutput = !generating && _generatedAudio != null && _generatedWavPath != null && File.Exists(_generatedWavPath);
        BtnPlay.IsEnabled = hasOutput;
        BtnStop.IsEnabled = hasOutput;
        BtnSaveAs.IsEnabled = hasOutput;
        SliderPosition.IsEnabled = hasOutput;
    }

    private void SetStageBadge(string text, Color color)
    {
        if (TxtStageBadge != null)
        {
            TxtStageBadge.Text = text;
            TxtStageBadge.Foreground = new SolidColorBrush(color);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  GENERATED AUDIO PLAYBACK
    // ════════════════════════════════════════════════════════════════════════

    private void BtnPlay_Click(object sender, RoutedEventArgs e)
    {
        if (_generatedWavPath == null || !File.Exists(_generatedWavPath))
            return;

        if (_genPlayer.State == PlaybackState.Stopped)
        {
            _refPlayer.Stop();
            BtnPlayRefAudio.Content = "▶ Play Ref";
        }

        try
        {
            double? startAt = null;
            if (_genPlayer.State == PlaybackState.Stopped)
            {
                double sliderSec = SliderPosition.Value;
                if (sliderSec > 0 && sliderSec < SliderPosition.Maximum - 0.05)
                    startAt = sliderSec;
                else
                    SetSliderValueSafely(0);
            }

            bool playing = _genPlayer.TogglePlayPause(_generatedWavPath, startAt);
            BtnPlay.Content = playing ? "⏸" : "▶";

            if (playing)
            {
                SliderPosition.Maximum = Math.Max(_genPlayer.TotalTime.TotalSeconds, 0.01);
                EnsurePlaybackTimerRunning();
            }
            else
            {
                _playbackTimer?.Stop();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not play generated audio:\n{ex.Message}", "Playback Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            StopGeneratedPlayback();
        }
    }

    private void EnsurePlaybackTimerRunning()
    {
        if (_playbackTimer == null)
        {
            _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _playbackTimer.Tick += (_, _) =>
            {
                if (_isUserDragging && Mouse.LeftButton == MouseButtonState.Released)
                    FinishSliderDrag();

                if (_genPlayer.State != PlaybackState.Stopped && !_isUserDragging)
                {
                    double pos = _genPlayer.CurrentTime.TotalSeconds;
                    SetSliderValueSafely(pos);
                    TxtPlayPosition.Text = FormatTime(pos);
                }
            };
        }
        _playbackTimer.Start();
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        StopGeneratedPlayback();
        SetSliderValueSafely(0);
        TxtPlayPosition.Text = "0:00";
    }

    private void StopGeneratedPlayback()
    {
        _playbackTimer?.Stop();
        _genPlayer.Stop();
        if (BtnPlay != null)
            BtnPlay.Content = "▶";
    }

    private void SliderPosition_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingSlider)
            return;

        if (_isUserDragging && Mouse.LeftButton == MouseButtonState.Released)
            _isUserDragging = false;

        TxtPlayPosition.Text = FormatTime(SliderPosition.Value);
        if (!_isUserDragging && _genPlayer.IsLoaded)
            _genPlayer.Seek(SliderPosition.Value);
    }

    private void SetSliderValueSafely(double value)
    {
        _isUpdatingSlider = true;
        try
        {
            SliderPosition.Value = Math.Clamp(value, SliderPosition.Minimum, SliderPosition.Maximum);
        }
        finally
        {
            _isUpdatingSlider = false;
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  FILE BROWSE & SAVE
    // ════════════════════════════════════════════════════════════════════════

    private void BtnBrowseAudio_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "WAV Audio (*.wav)|*.wav|All Audio Files (*.wav;*.mp3)|*.wav;*.mp3|All Files (*.*)|*.*",
            Title = "Select Reference Audio Recording"
        };
        if (dlg.ShowDialog() == true)
            TxtRefAudio.Text = dlg.FileName;
    }

    private void BtnSaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (_generatedAudio == null)
            return;

        var dlg = new SaveFileDialog
        {
            Filter = "WAV Audio (*.wav)|*.wav",
            DefaultExt = ".wav",
            FileName = "indicf5_output.wav",
            Title = "Save Synthesized Speech As WAV"
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                WavWriter.Save(dlg.FileName, _generatedAudio, sampleRate: _generatedSampleRate);
                AppendLog($"Saved output: {dlg.FileName}");
                TxtStatus.Text = $"✓ Saved to {dlg.FileName}";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to save audio file:\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  HELPERS
    // ════════════════════════════════════════════════════════════════════════

    private void AppendLog(string message)
    {
        string timestamp = DateTime.Now.ToString("HH:mm:ss");
        if (TxtLog.Inlines.Count >= MaxLogLines && TxtLog.Inlines.FirstInline != null)
            TxtLog.Inlines.Remove(TxtLog.Inlines.FirstInline);
        TxtLog.Inlines.Add(new Run($"[{timestamp}] {message}\n"));
        LogScroller.ScrollToEnd();
    }

    private void ClearLog()
    {
        TxtLog.Inlines.Clear();
    }

    private static void NormalizeOutputIfNeeded(float[] audio)
    {
        if (audio.Length == 0)
            return;

        float maxAbs = 0f;
        for (int i = 0; i < audio.Length; i++)
        {
            float abs = MathF.Abs(audio[i]);
            if (float.IsFinite(abs) && abs > maxAbs)
                maxAbs = abs;
        }

        if (maxAbs > 1.0f)
        {
            for (int i = 0; i < audio.Length; i++)
                audio[i] /= maxAbs;
        }
    }

    private static string ResolvePath(string path)
    {
        string trimmed = path.Trim().Trim('"');
        if (string.IsNullOrEmpty(trimmed))
            return trimmed;
        return Path.IsPathRooted(trimmed)
            ? trimmed
            : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), trimmed));
    }

    private static string? FindModelsDirectory()
    {
        foreach (string root in EnumerateSearchRoots())
        {
            string candidate = Path.Combine(root, "Models");
            if (File.Exists(Path.Combine(candidate, "F5_Metadata.onnx")))
                return candidate;
        }
        return null;
    }

    private static string? FindExistingFile(params string[] relativeCandidates)
    {
        foreach (string root in EnumerateSearchRoots())
        {
            foreach (string rel in relativeCandidates)
            {
                string candidate = Path.GetFullPath(Path.Combine(root, rel));
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    private static IEnumerable<string> EnumerateSearchRoots()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string start in new[] { AppDomain.CurrentDomain.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (int depth = 0; depth < 5 && dir != null; depth++, dir = dir.Parent)
            {
                if (seen.Add(dir.FullName))
                    yield return dir.FullName;
            }
        }
    }

    private static string FormatTime(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(seconds, 0));
        return ts.TotalMinutes >= 1
            ? $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}"
            : $"0:{ts.Seconds:D2}";
    }
}
