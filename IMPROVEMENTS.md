# IndicF5.Net – Improvement Analysis

Analysis date: 2026-09-19. Based on a read-through of the three sibling folders under `D:\AI`.
Status legend: `[x]` done, `[ ]` open.

## 1. How the three folders connect

| Folder | Role | Notes |
|---|---|---|
| `IndicF5/` | PyTorch reference (`test.py`, `.venv`, sample outputs) | Golden reference for quality/timing comparisons. `my_voice.wav` is 8.54 s, 48 kHz stereo 24-bit. |
| `F5-TTS-ONNX/` | Export + optimize toolchain (fork of DakeQQ/F5-TTS-ONNX) | Produces `F5_Preprocess/Transformer/Decode/Metadata.onnx`. Has **uncommitted** local edits to `Export_F5.py` and an untracked `indicf5_v0.yaml`. |
| `IndicF5.Net/` | WPF app (.NET 10, ONNX Runtime CPU, NAudio) | Runs the 3-stage pipeline: Preprocess -> Transformer x N steps -> Decode (Vocos + iSTFT). |

`Models/F5_Metadata.onnx` says: `model_series=v0, sample_rate=24000, hop_length=256, max_signal_length=4096, nfe_step=32`.
The transformer is FP32 (1.32 GB).

Test machine: i5-1135G7 (4 cores / 8 threads, AVX-512 + VNNI), Intel Iris Xe, 15.8 GB RAM.

## 2. Correctness bugs

### 2.1 [x] 8 / 16 step options produced under-denoised audio (first batch)
The exported transformer contains a precomputed time-step / delta-t table for exactly `nfe_step` steps
(`F5-TTS-ONNX/Export_ONNX/F5_TTS/Export_F5.py:1000-1002`, sway coefficient -1). The app ran only the first N
indices, so 8 steps integrated the ODE to about t = 0.08 and 16 steps to about t = 0.29 instead of 1.0.

Fix: the step count is now read from `F5_Metadata.onnx` and shown read-only in the UI. To get a faster model,
**re-export** with a matching schedule:

```powershell
cd D:\AI\F5-TTS-ONNX\Export_ONNX\F5_TTS
python Export_F5.py --model_series v0 --nfe_step 16
```

The exporter has tuned (EPSS) schedules for 5, 6, 7, 10, 12 and 16 steps (`get_epss_timesteps`). Check quality on
Marathi against the PyTorch output before adopting a lower step count.

### 2.2 [x] Text was only split on newlines (first batch)
A single paragraph became one chunk, and its duration was silently clamped to 4096 frames, so speech came out
rushed or cut off. The Python reference raises an error in that situation.

Fix: `TextChunker` splits on `।` `.` `?` `!` and newlines (not on decimals like `3.5`), then on `,` / `;`, then on
word boundaries, and packs sentences into chunks that fit the frame budget. If a chunk still would not fit, the
engine shrinks the limit and re-chunks, and throws a clear error instead of silently clamping.

### 2.3 [x] Chunks were concatenated raw (first batch)
No fade or pause between chunks caused clicks and abrupt joins.

Fix: each chunk is trimmed of leading/trailing near-silence, faded in/out (about 8 ms) and joined with a fixed pause
(`IndicF5Engine.ChunkPauseMs`, default 150 ms).

### 2.4 [x] Model geometry was hard-coded
Hop length, sample rate, max signal length and steps are now read from `F5_Metadata.onnx`.

### 2.4b [x] Use-after-free in the diffusion loop (found while testing, pre-existing)
`IndicF5Engine.GenerateSingleChunk` kept `stepResults.First().Value` (a tensor backed by native memory owned by
`stepResults`) as the next step's input, but `stepResults` is disposed at the end of every loop iteration. The next
step and the vocoder therefore read freed memory. Symptom: with ONNX Runtime 1.29.0 the 32-step output was entirely
NaN (silent WAV) and the 16-step output was almost silent (RMS 0.0069, 63% exact zeros); the August output only
worked by luck of where the runtime reused memory. Fix: copy the result (`ToArray()`) before it is disposed.
After the fix: 4.35 s clip, no NaN, peak 0.48, RMS 0.074 (Python reference RMS 0.10).
Lesson: never keep `.Value` of an ORT output beyond the lifetime of its `DisposableNamedOnnxValue`.

### 2.5 [ ] App only works when launched from the project folder
`IndicF5.Net.csproj` does not copy `Models/` to the output directory, so launching the exe from `bin\` or Visual Studio
reports "Models directory not found". There is also a machine-specific fallback to `..\IndicF5\my_voice.wav`.
Add a model-folder setting (persisted) or `CopyToOutputDirectory` for `Models\vocab.txt` + a download step.

## 3. Performance

**Measured (2026-09-19, FP32 CPU, one 1733-frame batch = 800 reference frames + 933 generated):**

| Setting (transformer session) | Seconds per diffusion step |
|---|---|
| 4 intra-op threads | 10.4 |
| 8 intra-op threads (current app default) | 10.4 |
| 4 threads, `allow_spinning=0` | 11.2 (worse) |
| 4 threads, `EnableMemoryPattern=false` | 11.5 (worse) |

In a cold burst one batch would be about 5.5 minutes (32 x 10.4 s). About 0.66 GFLOP x 2 (cond + uncond) x 1733 frames
is 2.3 TFLOP per step, i.e. roughly 220 GFLOPS effective: the CPU is doing its job, and thread/session tuning does
**not** help. The levers are less compute per step (fewer steps, INT8 / lower-precision weights), fewer frames per
batch (short reference clip), or different hardware (GPU/DirectML) - see the throttling note below for the real-world
sustained speed.

**Sustained load throttles this laptop.** In a full generation the first ~10 steps ran at 10-14 s each, then the
speed collapsed to 65-100 s per step and kept getting worse (step timestamps: 123 s at step 10, 334 s at step 12,
about 1350 s at step 25, about 100 s per step in batch 2). During the slow phase the CPU sat at 100% utilization but only
24-29% of its maximum frequency (measured with `typeperf "\Processor Information(_Total)\% of Maximum Frequency"`),
on AC power with the Balanced plan. So the 10 s/step figure above is a burst number; sustained generation is 6-9x
slower. The single-step benchmark is only valid for short runs. Even a light system query hangs while the run is going.

Consequences:
- Total compute is what matters: 16-step re-export and INT8/lower-precision weights help twice, because less work also
  means less heat before throttling starts.
- Try hardware-side fixes: Windows "Best performance" power mode, the vendor's performance/thermal profile, clean fans,
  hard surface, and check whether the firmware lowers the power limit after a minute (common on 15 W U-series CPUs).
- GPU (DirectML) moves work off the throttled CPU cores, but the Iris Xe shares the same thermal budget, so measure
  with a run of several minutes, not one step.

- [ ] **GPU via DirectML**: add `Microsoft.ML.OnnxRuntime.DirectML`, `AppendExecutionProvider_DML`, use graphs from
  `Optimize_ONNX_DML.py`. Iris Xe may or may not beat the CPU - measure.
- [ ] **IOBinding + ping-pong buffers** (as in `Inference_F5_TTS_ONNX.py`) so rope / cond tensors are not re-created
  and copied every step. Negligible on CPU, important on GPU.
- [ ] **Quantization**: `Optimize_ONNX.py` currently uses `F32` for every graph. Try `DYNAMIC` (INT8) or `Q8`/`Q4`
  (MatMulNBits) for `F5_Transformer`. Validate quality against the PyTorch output.
- [x] **Fewer steps via proper re-export** (see 2.1): exported to
  `F5-TTS-ONNX/Export_ONNX/F5_TTS/F5_ONNX_nfe16/` (about 6 minutes; checkpoint load reported 0 missing / 0 unexpected
  keys). Same 4.35 s test sentence: 16 steps took about 295 s vs about 875 s for 32 steps on the throttled laptop.
  Not yet adopted into `IndicF5.Net/Models`; needs a listening check first (EPSS 16-step schedule).
- [x] **Session tuning** - measured, no gain: 4 vs 8 threads is identical (10.4 s/step), `allow_spinning=0` and
  `EnableMemoryPattern=false` are about 8% slower. Leave the session options as they are.
  (Still open, minor: drop the unused `InterOpNumThreads`, cache the optimized graph via `OptimizedModelFilePath`.)
- [ ] **Streaming playback**: start playing chunk 1 while later chunks are generated.
- [ ] Keep the reference clip short (about 6-10 s): every chunk pays the reference frames again.

## 4. Quality / safety

- [ ] **Tokenizer parity**: `TextTokenizer` uses `Trim()`, which drops six vocab entries (line 0 space, NBSP, thin
  spaces, ...). It works only because the fallback ID 0 happens to be the space token. Use `TrimEnd('\r', '\n')` like the
  Python script.
- [ ] **Text normalization**: digits are not converted to words (Marathi/Hindi numerals), and Latin words inside
  Devanagari text do not get the space handling the Python script applies.
- [ ] **Silent weight loading** in `F5-TTS-ONNX/.../Export_F5.py` (`load_state_dict(..., strict=False)`): a key mismatch
  would leave layers randomly initialised without an error. Print missing/unexpected keys and assert they are empty.
- [ ] **Golden parity test**: fixed text + reference clip run through `IndicF5/test.py` and through the ONNX app;
  compare duration and log-mel distance. Guards every optimization above.
- [ ] Reproducibility: expose a noise seed (needs the noise to be an input, or a fixed seed at export).

## 5. Housekeeping

- [ ] Commit the local changes in `F5-TTS-ONNX` (fork/branch) and document the export command in `README.md`
  (currently the README does not say how the four ONNX files are produced).
- [ ] Remove dead code: `AudioUtils.Normalize`, `Int16ToFloat`, `WavWriter.SaveFloat32`, `TextTokenizer.Detokenize`,
  unused `PadId/BosId/EosId`; consider NAudio's `WaveFileWriter` instead of `WavWriter`.
- [ ] Remove stale `bin/Debug/net10.0` output, the `Console.WriteLine` in `TextTokenizer` (WinExe has no console).
- [ ] `AppendLog` does `TxtLog.Text += ...` per progress event (O(n^2) with long runs).
- [ ] `WaveOut` -> `WaveOutEvent`; split the 667-line `MainWindow.xaml.cs` (MVVM or at least a playback helper).
- [ ] No tests: add a small test project for `TextChunker`, `TextTokenizer`, `AudioUtils`.

## 6. Suggested order

1. First batch (2.1 - 2.4) - done in this change.
2. Benchmark RTF, then DirectML and/or 16-step re-export.
3. Quantization + golden parity test.
4. Tokenizer/normalization parity, model-folder setting, housekeeping.
