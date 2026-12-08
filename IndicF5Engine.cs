using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.Text;

namespace IndicF5.Net;

/// <summary>
/// Core inference engine for IndicF5 TTS using ONNX Runtime in .NET 10.
/// 
/// Pipeline architecture:
///   1. F5_Preprocess.onnx  - Mel extraction, ConvNeXtV2 text embedding, RoPE tables, initial noise
///   2. F5_Transformer.onnx - DiT diffusion step (iterated nfe_step times, read from F5_Metadata.onnx)
///   3. F5_Decode.onnx      - Vocos neural vocoder + iSTFT reconstruction
/// </summary>
public class IndicF5Engine : IDisposable
{
    private readonly InferenceSession _preprocess;
    private readonly InferenceSession _transformer;
    private readonly InferenceSession _decode;
    private readonly TextTokenizer _tokenizer;

    private const int PreferredMinChunkBytes = 80;
    private const int HardMinChunkBytes = 16;
    private const float MinReferenceDurationSec = 0.5f;
    private const int FadeMs = 8;
    private const int ChunkEdgePaddingMs = 40;

    private readonly int _hopLength;
    private readonly int _maxSignalLength;
    private readonly int _modelSampleRate;
    private readonly int _inSampleRate;

    /// <summary>Diffusion steps baked into the exported transformer (its time-step table has exactly this many entries).</summary>
    public int NumSteps { get; }
    public int SampleRate { get; }
    public float Speed { get; set; } = 1.0f;
    public int ChunkPauseMs { get; set; } = 150;
    public bool IsLoaded { get; private set; }

    public IndicF5Engine(string modelDir, IProgress<GenerationProgress>? progress = null)
    {
        string metadataPath = Path.Combine(modelDir, "F5_Metadata.onnx");
        string preprocessPath = Path.Combine(modelDir, "F5_Preprocess.onnx");
        string transformerPath = Path.Combine(modelDir, "F5_Transformer.onnx");
        string decodePath = Path.Combine(modelDir, "F5_Decode.onnx");
        string vocabPath = Path.Combine(modelDir, "vocab.txt");

        foreach (var file in new[] { metadataPath, preprocessPath, transformerPath, decodePath, vocabPath })
        {
            if (!File.Exists(file))
                throw new FileNotFoundException($"Required model file not found: {file}");
        }

        var metadata = ReadMetadata(metadataPath);
        _hopLength = GetMetadataInt(metadata, "hop_length");
        _maxSignalLength = GetMetadataInt(metadata, "max_signal_length");
        _modelSampleRate = GetMetadataInt(metadata, "sample_rate");
        _inSampleRate = GetMetadataInt(metadata, "in_sample_rate");
        SampleRate = GetMetadataInt(metadata, "out_sample_rate");
        NumSteps = GetMetadataInt(metadata, "nfe_step");

        var sessionOptions = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            InterOpNumThreads = 1,
            IntraOpNumThreads = Environment.ProcessorCount,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableCpuMemArena = true
        };

        progress?.Report(new GenerationProgress("Loading", 0, 3, 0, 0, "Loading F5_Preprocess.onnx..."));
        _preprocess = new InferenceSession(preprocessPath, sessionOptions);

        progress?.Report(new GenerationProgress("Loading", 1, 3, 0, 0, "Loading F5_Transformer.onnx..."));
        _transformer = new InferenceSession(transformerPath, sessionOptions);

        progress?.Report(new GenerationProgress("Loading", 2, 3, 0, 0, "Loading F5_Decode.onnx..."));
        _decode = new InferenceSession(decodePath, sessionOptions);

        _tokenizer = new TextTokenizer(vocabPath);
        progress?.Report(new GenerationProgress("Loading", 3, 3, 0, 0,
            $"Models loaded. Vocabulary: {_tokenizer.VocabSize} tokens, {NumSteps} diffusion steps, max {_maxSignalLength} frames."));

        IsLoaded = true;
    }

    /// <summary>
    /// Generate speech audio from text using voice cloning from a reference audio file.
    /// Automatically chunks long multi-sentence text into batches.
    /// </summary>
    public float[] Generate(
        string text,
        string refAudioPath,
        string refText,
        IProgress<GenerationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Text to synthesize is empty.", nameof(text));
        if (string.IsNullOrWhiteSpace(refText))
            throw new ArgumentException("Reference text is empty.", nameof(refText));
        if (Speed <= 0f || !float.IsFinite(Speed))
            throw new ArgumentOutOfRangeException(nameof(Speed), "Speed must be a positive finite number.");

        float[] refAudio = AudioUtils.LoadWav(refAudioPath, _inSampleRate);
        float refDurationSec = refAudio.Length / (float)_inSampleRate;
        int refFrames = GetReferenceFrames(refAudio.Length);
        if (refAudio.Length == 0 || refDurationSec < MinReferenceDurationSec || refFrames < 2)
            throw new ArgumentException(
                $"Reference audio is too short ({refDurationSec:F2}s). Please use at least {MinReferenceDurationSec:F1}s of audio.",
                nameof(refAudioPath));

        var chunks = PlanChunks(text, refText, refDurationSec, refFrames);
        int totalBatches = chunks.Count;

        progress?.Report(new GenerationProgress("Preprocessing", 0, NumSteps, 0, totalBatches,
            $"Splitting text into {totalBatches} batch(es)..."));

        var combinedAudio = new List<float>();
        int pauseSamples = SampleRate * ChunkPauseMs / 1000;
        int fadeSamples = SampleRate * FadeMs / 1000;
        int edgePaddingSamples = SampleRate * ChunkEdgePaddingMs / 1000;

        for (int i = 0; i < chunks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(new GenerationProgress("Preprocessing", 0, NumSteps, i + 1, totalBatches,
                $"Batch {i + 1}/{totalBatches}: \"{Truncate(chunks[i], 60)}\""));

            var chunkAudio = GenerateSingleChunk(chunks[i], refAudio, refText, i + 1, totalBatches, progress, cancellationToken);
            chunkAudio = AudioUtils.TrimSilence(chunkAudio, edgePaddingSamples);
            AudioUtils.ApplyFades(chunkAudio, fadeSamples);

            if (i > 0 && pauseSamples > 0)
                combinedAudio.AddRange(new float[pauseSamples]);
            combinedAudio.AddRange(chunkAudio);
        }

        progress?.Report(new GenerationProgress("Complete", NumSteps, NumSteps, totalBatches, totalBatches,
            $"Generation complete! Total samples: {combinedAudio.Count} ({combinedAudio.Count / (float)SampleRate:F2}s)"));

        return combinedAudio.ToArray();
    }

    /// <summary>
    /// Generate audio for a single sentence/text chunk.
    /// </summary>
    private float[] GenerateSingleChunk(
        string text,
        float[] refAudio,
        string refText,
        int batchIndex,
        int totalBatches,
        IProgress<GenerationProgress>? progress,
        CancellationToken cancellationToken)
    {
        int audioLen = refAudio.Length;
        int refAudioLen = GetReferenceFrames(audioLen);

        // ── 1. Tokenize Text ────────────────────────────────────────────────
        string fullText = refText.Trim() + " " + text.Trim();
        int[] textIdsRaw = _tokenizer.Tokenize(fullText);

        var textIdsTensor = new DenseTensor<int>(textIdsRaw, new[] { 1, textIdsRaw.Length });

        long maxDuration = EstimateMaxDuration(refAudioLen, refText, text, textIdsRaw.Length);
        if (maxDuration > _maxSignalLength)
            throw new InvalidOperationException(
                $"Batch needs {maxDuration} frames but the exported model supports at most {_maxSignalLength}.");

        progress?.Report(new GenerationProgress("Preprocessing", 0, NumSteps, batchIndex, totalBatches,
            $"Batch {batchIndex}: {textIdsRaw.Length} tokens, {maxDuration} frames"));

        // ── 2. Run Preprocess ────────────────────────────────────────────────
        var audioTensor = new DenseTensor<float>(refAudio, new[] { 1, 1, audioLen });
        var durationTensor = new DenseTensor<long>(new[] { maxDuration }, new[] { 1 });

        var preprocessInputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("audio", audioTensor),
            NamedOnnxValue.CreateFromTensor("text_ids", textIdsTensor),
            NamedOnnxValue.CreateFromTensor("max_duration", durationTensor)
        };

        cancellationToken.ThrowIfCancellationRequested();

        using var runOptions = new RunOptions();
        using var cancelRegistration = cancellationToken.Register(() =>
        {
            try
            {
                runOptions.Terminate = true;
            }
            catch (ObjectDisposedException)
            {
            }
        });

        using var preResults = RunWithCancellation(_preprocess, preprocessInputs, runOptions, cancellationToken);
        var preOutputs = preResults.ToDictionary(r => r.Name, r => r);

        var noiseTensor = preOutputs["noise"].Value as DenseTensor<float> ?? preOutputs["noise"].AsTensor<float>().ToDenseTensor();
        var ropeCosTensor = preOutputs["rope_cos"].Value as DenseTensor<float> ?? preOutputs["rope_cos"].AsTensor<float>().ToDenseTensor();
        var ropeSinTensor = preOutputs["rope_sin"].Value as DenseTensor<float> ?? preOutputs["rope_sin"].AsTensor<float>().ToDenseTensor();
        var catMelTextTensor = preOutputs["cat_mel_text"].Value as DenseTensor<float> ?? preOutputs["cat_mel_text"].AsTensor<float>().ToDenseTensor();
        var catMelTextDropTensor = preOutputs["cat_mel_text_drop"].Value as DenseTensor<float> ?? preOutputs["cat_mel_text_drop"].AsTensor<float>().ToDenseTensor();

        var refSignalLenVal = preOutputs["ref_signal_len"];
        var rmsScaleVal = preOutputs["rms_scale"];
        var refMelTailVal = preOutputs["ref_mel_tail"];

        // ── 3. Run Diffusion Transformer Loop ────────────────────────────────
        DenseTensor<float> currentState = noiseTensor;

        for (int step = 0; step < NumSteps; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var stepTensor = new DenseTensor<int>(new[] { step }, new[] { 1 });

            var transformerInputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("noise", currentState),
                NamedOnnxValue.CreateFromTensor("rope_cos", ropeCosTensor),
                NamedOnnxValue.CreateFromTensor("rope_sin", ropeSinTensor),
                NamedOnnxValue.CreateFromTensor("cat_mel_text", catMelTextTensor),
                NamedOnnxValue.CreateFromTensor("cat_mel_text_drop", catMelTextDropTensor),
                NamedOnnxValue.CreateFromTensor("time_step", stepTensor)
            };

            using var stepResults = RunWithCancellation(_transformer, transformerInputs, runOptions, cancellationToken);
            // The result tensor is backed by native memory owned by stepResults; copy it out before it is disposed.
            var denoised = stepResults.First().AsTensor<float>();
            currentState = new DenseTensor<float>(denoised.ToArray(), denoised.Dimensions.ToArray());

            progress?.Report(new GenerationProgress("Diffusion", step, NumSteps, batchIndex, totalBatches,
                $"Batch {batchIndex}/{totalBatches} — Step {step + 1}/{NumSteps}"));
        }

        // ── 4. Run Vocos Decode ──────────────────────────────────────────────
        progress?.Report(new GenerationProgress("Decoding", NumSteps, NumSteps, batchIndex, totalBatches,
            $"Batch {batchIndex}: Decoding mel → waveform (Vocos + iSTFT)..."));

        cancellationToken.ThrowIfCancellationRequested();

        var decodeInputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("denoised", currentState),
            NamedOnnxValue.CreateFromTensor("ref_signal_len", refSignalLenVal.AsTensor<long>()),
            NamedOnnxValue.CreateFromTensor("rms_scale", rmsScaleVal.AsTensor<float>()),
            NamedOnnxValue.CreateFromTensor("ref_mel_tail", refMelTailVal.AsTensor<float>())
        };

        using var decResults = RunWithCancellation(_decode, decodeInputs, runOptions, cancellationToken);
        var audioOutput = decResults.First().AsTensor<float>().ToArray();
        for (int i = 0; i < audioOutput.Length; i++)
        {
            if (!float.IsFinite(audioOutput[i]))
                throw new InvalidOperationException("Model produced non-finite (NaN/Infinity) audio samples.");
        }

        progress?.Report(new GenerationProgress("Decoding", NumSteps, NumSteps, batchIndex, totalBatches,
            $"Batch {batchIndex}: Generated {audioOutput.Length / (float)SampleRate:F2}s of audio"));

        return audioOutput;
    }

    private static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> RunWithCancellation(
        InferenceSession session,
        IReadOnlyCollection<NamedOnnxValue> inputs,
        RunOptions runOptions,
        CancellationToken cancellationToken)
    {
        try
        {
            return session.Run(inputs, session.OutputNames, runOptions);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    /// <summary>
    /// Split text into sentence-aware batches whose estimated length fits the exported model's frame limit.
    /// </summary>
    private List<string> PlanChunks(string text, string refText, float refDurationSec, int refFrames)
    {
        int refTextBytes = Encoding.UTF8.GetByteCount(refText.Trim());

        // Same budget F5-TTS uses upstream: total clip stays around 22 s including the reference.
        float genBudgetSec = 22f - refDurationSec;
        if (genBudgetSec < 3f)
            throw new InvalidOperationException(
                $"Reference audio is {refDurationSec:F1}s long. Use a clip of at most ~15 s so there is room to generate speech.");

        float bytesPerSec = refTextBytes / Math.Max(refDurationSec, 1f);
        int maxBytes = (int)Math.Clamp(bytesPerSec * (double)genBudgetSec * Speed, PreferredMinChunkBytes, int.MaxValue / 2);

        var chunks = TextChunker.Chunk(text, maxBytes);
        while (!FitsFrameBudget(chunks) && maxBytes > HardMinChunkBytes)
        {
            int nextMaxBytes = Math.Max(HardMinChunkBytes, maxBytes * 3 / 4);
            if (nextMaxBytes == maxBytes)
                break;
            maxBytes = nextMaxBytes;
            chunks = TextChunker.Chunk(text, maxBytes);
        }

        if (chunks.Count == 0)
            throw new ArgumentException("Text to synthesize produced no speakable chunks.", nameof(text));
        if (!FitsFrameBudget(chunks))
            throw new InvalidOperationException(
                $"Text cannot be split to fit the model's {_maxSignalLength}-frame limit with this reference clip. Use a shorter reference clip.");

        return chunks;

        bool FitsFrameBudget(List<string> candidates) => candidates.All(chunk =>
        {
            int tokens = _tokenizer.Tokenize(refText.Trim() + " " + chunk.Trim()).Length;
            return EstimateMaxDuration(refFrames, refText, chunk, tokens) <= _maxSignalLength;
        });
    }

    private int GetReferenceFrames(int refSamplesAtInputRate)
        => (int)((long)refSamplesAtInputRate * _modelSampleRate / _inSampleRate) / _hopLength;

    private long EstimateMaxDuration(int refFrames, string refText, string chunk, int tokenCount)
    {
        int refTextByteLen = Encoding.UTF8.GetByteCount(refText.Trim());
        int genTextByteLen = Encoding.UTF8.GetByteCount(chunk.Trim());

        double speed = genTextByteLen < 10 ? 0.3 : Speed;
        double totalFrames = refFrames + (refFrames / (double)Math.Max(refTextByteLen, 1) * genTextByteLen / speed);
        long duration = !double.IsFinite(totalFrames) || totalFrames >= long.MaxValue
            ? long.MaxValue
            : (long)totalFrames;
        return Math.Max(Math.Max((long)tokenCount, (long)refFrames + 1) + 1, duration);
    }

    private static Dictionary<string, string> ReadMetadata(string path)
    {
        using var session = new InferenceSession(path);
        return session.ModelMetadata.CustomMetadataMap.ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    private static int GetMetadataInt(Dictionary<string, string> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var value) || !int.TryParse(value, out int result) || result <= 0)
            throw new InvalidDataException($"F5_Metadata.onnx is missing a valid '{key}' entry.");
        return result;
    }

    private static string Truncate(string s, int maxLen)
        => s.Length <= maxLen ? s : s[..maxLen] + "…";

    public void Dispose()
    {
        _preprocess.Dispose();
        _transformer.Dispose();
        _decode.Dispose();
        GC.SuppressFinalize(this);
    }
}
