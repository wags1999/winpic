using System.IO.Compression;
using Microsoft.ML.OnnxRuntime;

namespace WinPic.AI.Onnx;

public sealed record OnnxModelDescriptor(
    string Key,
    string FileName,
    string DisplayName,
    string DownloadUrl,
    long ApproximateSizeMb,
    IReadOnlyList<string>? FallbackUrls = null,
    string? ZipArchiveUrl = null,
    IReadOnlyList<string>? ZipEntryFileNames = null);

/// <summary>
/// Manages local ONNX model storage (%LocalAppData%\WinPic\Models), DirectML GPU session creation
/// (with automatic CPU fallback), and resilient on-demand model downloads with official GitHub + mirror fallbacks.
/// </summary>
public sealed class OnnxModelManager
{
    private const string OfficialBuffaloSZipUrl =
        "https://github.com/deepinsight/insightface/releases/download/v0.7/buffalo_s.zip";

    public static readonly OnnxModelDescriptor FaceDetectModel = new(
        "face_detect",
        "det_500m.onnx",
        "SCRFD-500M (Face Detection)",
        "https://huggingface.co/deepghs/insightface/resolve/main/buffalo_s/det_500m.onnx",
        3,
        FallbackUrls:
        [
            "https://huggingface.co/tonythethompson/insightface-buffalo-s-onnx/resolve/main/det_500m.onnx",
            "https://huggingface.co/WePrompt/buffalo_sc/resolve/main/det_500m.onnx"
        ],
        ZipArchiveUrl: OfficialBuffaloSZipUrl,
        ZipEntryFileNames: ["det_500m.onnx", "scrfd_500m_bnkps.onnx"]);

    public static readonly OnnxModelDescriptor FaceEmbedModel = new(
        "face_embed",
        "w600k_mbf.onnx",
        "ArcFace MobileFaceNet (Face Recognition)",
        "https://huggingface.co/deepghs/insightface/resolve/main/buffalo_s/w600k_mbf.onnx",
        13,
        FallbackUrls:
        [
            "https://huggingface.co/tonythethompson/insightface-buffalo-s-onnx/resolve/main/w600k_mbf.onnx",
            "https://huggingface.co/WePrompt/buffalo_sc/resolve/main/w600k_mbf.onnx"
        ],
        ZipArchiveUrl: OfficialBuffaloSZipUrl,
        ZipEntryFileNames: ["w600k_mbf.onnx"]);

    public static readonly OnnxModelDescriptor ClipVisionModel = new(
        "clip_vision",
        "clip_vision.onnx",
        "CLIP ViT-B/32 Vision Encoder",
        "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/onnx/vision_model_quantized.onnx",
        88,
        FallbackUrls:
        [
            "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/onnx/vision_model_int8.onnx",
            "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/onnx/vision_model.onnx"
        ]);

    public static readonly OnnxModelDescriptor ClipTextModel = new(
        "clip_text",
        "clip_text.onnx",
        "CLIP ViT-B/32 Text Encoder",
        "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/onnx/text_model_quantized.onnx",
        64,
        FallbackUrls:
        [
            "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/onnx/text_model_int8.onnx",
            "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/onnx/text_model.onnx"
        ]);

    public static readonly OnnxModelDescriptor ClipVocabFile = new(
        "clip_vocab",
        "clip_vocab.json",
        "CLIP Tokenizer Vocabulary",
        "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/vocab.json",
        1);

    public static readonly IReadOnlyList<OnnxModelDescriptor> AllModels =
    [
        FaceDetectModel,
        FaceEmbedModel,
        ClipVisionModel,
        ClipTextModel,
        ClipVocabFile
    ];

    public string ModelsDirectory { get; }

    public OnnxModelManager(string modelsDirectory)
    {
        ModelsDirectory = modelsDirectory;
        Directory.CreateDirectory(ModelsDirectory);
    }

    public string GetModelPath(OnnxModelDescriptor descriptor)
        => Path.Combine(ModelsDirectory, descriptor.FileName);

    public bool IsModelInstalled(OnnxModelDescriptor descriptor)
    {
        var path = GetModelPath(descriptor);
        return File.Exists(path) && new FileInfo(path).Length > 1024;
    }

    public bool AreFaceModelsInstalled => IsModelInstalled(FaceDetectModel) && IsModelInstalled(FaceEmbedModel);
    public bool AreClipModelsInstalled => IsModelInstalled(ClipVisionModel) && IsModelInstalled(ClipTextModel) && IsModelInstalled(ClipVocabFile);

    public string GetStatusSummary()
    {
        var face = AreFaceModelsInstalled ? "Face AI: Ready" : "Face AI: Not downloaded";
        var clip = AreClipModelsInstalled ? "CLIP Vision: Ready" : "CLIP Vision: Not downloaded";
        return $"{face} · {clip}";
    }

    public static SessionOptions CreateDirectMlSessionOptions(
        IReadOnlyDictionary<string, long>? freeDimensionOverrides = null,
        int deviceId = 0)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, // Required by DirectML
            EnableMemoryPattern = false                   // Required by DirectML
        };

        if (freeDimensionOverrides is not null)
        {
            foreach (var (dimName, dimVal) in freeDimensionOverrides)
            {
                if (!string.IsNullOrWhiteSpace(dimName) && dimVal > 0)
                {
                    options.AddFreeDimensionOverrideByName(dimName, dimVal);
                }
            }
        }

        options.AppendExecutionProvider_DML(deviceId);
        return options;
    }

    public static SessionOptions CreateDirectMlOrCpuSessionOptions()
    {
        try
        {
            return CreateDirectMlSessionOptions();
        }
        catch
        {
            return new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                EnableMemoryPattern = true
            };
        }
    }

    public static InferenceSession CreateCpuSession(string modelPath)
    {
        using var cpuOpts = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            EnableMemoryPattern = true
        };
        return new InferenceSession(modelPath, cpuOpts);
    }

    /// <summary>
    /// Inspects symbolic input dimensions (e.g. dynamic batch/height/width) on a model and creates
    /// a DirectML GPU session with those dimensions pinned statically so DirectML executes on GPU
    /// instead of failing on dynamic shapes. Automatically falls back to CPU if DirectML is unavailable.
    /// </summary>
    public static (InferenceSession Session, string Provider, string? FallbackReason) CreatePinnedDirectMlOrCpuSession(
        string modelPath,
        int targetHeight,
        int targetWidth,
        int batchSize = 1)
    {
        // Step 1: Discover symbolic dimension names from a quick lightweight metadata read
        var overrides = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            using var peekOpts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL,
                EnableMemoryPattern = false
            };
            using var peek = new InferenceSession(modelPath, peekOpts);
            foreach (var kv in peek.InputMetadata)
            {
                var syms = kv.Value.SymbolicDimensions;
                var dims = kv.Value.Dimensions;
                if (syms is null || dims is null) continue;
                for (var i = 0; i < Math.Min(syms.Length, dims.Length); i++)
                {
                    if (dims[i] > 0 || string.IsNullOrWhiteSpace(syms[i])) continue;
                    var dimValue = i switch
                    {
                        0 => batchSize,
                        2 => targetHeight,
                        3 => targetWidth,
                        _ => 0
                    };
                    if (dimValue > 0)
                    {
                        overrides[syms[i]] = dimValue;
                    }
                }
            }
        }
        catch { }

        // Step 2: Try DirectML GPU with pinned static dimensions + dry-run verification
        InferenceSession? dmlSession = null;
        string? dmlError = null;
        try
        {
            using var dmlOpts = CreateDirectMlSessionOptions(overrides, deviceId: 0);
            dmlSession = new InferenceSession(modelPath, dmlOpts);

            var inputName = dmlSession.InputNames[0];
            var meta = dmlSession.InputMetadata[inputName];
            var h = meta.Dimensions is { Length: >= 4 } d && d[2] > 0 ? d[2] : targetHeight;
            var w = meta.Dimensions is { Length: >= 4 } d2 && d2[3] > 0 ? d2[3] : targetWidth;
            var dummy = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>([batchSize, 3, h, w]);
            using var _ = dmlSession.Run([NamedOnnxValue.CreateFromTensor(inputName, dummy)]);
            return (dmlSession, "DirectML GPU", null);
        }
        catch (Exception ex)
        {
            dmlError = ex.Message;
            dmlSession?.Dispose();
        }

        // Step 3: Verified CPU fallback
        var cpuSession = CreateCpuSession(modelPath);
        return (cpuSession, "CPU", dmlError);
    }

    /// <summary>
    /// Creates an ONNX InferenceSession using DirectML GPU first, and automatically retries on CPU
    /// if the model contains quantized operators (e.g. DynamicQuantizeLinear / MatMulInteger) unsupported by DirectML.
    /// </summary>
    public static InferenceSession CreateSessionWithFallback(string modelPath)
    {
        try
        {
            using var dmlOpts = CreateDirectMlOrCpuSessionOptions();
            return new InferenceSession(modelPath, dmlOpts);
        }
        catch
        {
            return CreateCpuSession(modelPath);
        }
    }

    public async Task DownloadAllMissingModelsAsync(IProgress<(string ModelName, double Percent)>? progress = null, CancellationToken ct = default)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = true };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WinPic/1.0");

        // Step 1: Try direct lightweight ONNX downloads first (~16 MB for Face AI instead of 155 MB full zip)
        var failedFaceModels = new List<OnnxModelDescriptor>();
        foreach (var model in AllModels)
        {
            if (IsModelInstalled(model)) continue;

            var candidateUrls = new List<string> { model.DownloadUrl };
            if (model.FallbackUrls is { Count: > 0 })
            {
                candidateUrls.AddRange(model.FallbackUrls);
            }

            Exception? lastError = null;
            var succeeded = false;

            foreach (var url in candidateUrls)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await DownloadSingleFileAsync(http, url, GetModelPath(model), model.DisplayName, model.ApproximateSizeMb, progress, ct).ConfigureAwait(false);
                    succeeded = true;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }

            if (!succeeded)
            {
                if (!string.IsNullOrEmpty(model.ZipArchiveUrl))
                {
                    failedFaceModels.Add(model);
                }
                else
                {
                    throw new InvalidOperationException(
                        $"Failed to download {model.DisplayName} ({model.FileName}) from all mirrors. Last error: {lastError?.Message}",
                        lastError);
                }
            }
        }

        // Step 2: Official DeepInsight GitHub release zip fallback if any face model failed from direct mirrors
        if (failedFaceModels.Count > 0 && !AreFaceModelsInstalled)
        {
            await TryDownloadAndExtractBuffaloSZipAsync(http, progress, ct).ConfigureAwait(false);
            foreach (var missing in failedFaceModels)
            {
                if (!IsModelInstalled(missing))
                {
                    throw new InvalidOperationException(
                        $"Failed to download {missing.DisplayName} ({missing.FileName}) from Hugging Face mirrors and official GitHub buffalo_s.zip.");
                }
            }
        }
    }

    private async Task TryDownloadAndExtractBuffaloSZipAsync(
        HttpClient http,
        IProgress<(string ModelName, double Percent)>? progress,
        CancellationToken ct)
    {
        var zipTmpPath = Path.Combine(ModelsDirectory, "buffalo_s.zip.download.tmp");
        try
        {
            await DownloadSingleFileAsync(
                http,
                OfficialBuffaloSZipUrl,
                zipTmpPath,
                "InsightFace Face AI Pack (buffalo_s)",
                approximateSizeMb: 155,
                progress,
                ct).ConfigureAwait(false);

            using var archive = ZipFile.OpenRead(zipTmpPath);
            var faceModels = new[] { FaceDetectModel, FaceEmbedModel };
            foreach (var model in faceModels)
            {
                if (IsModelInstalled(model)) continue;
                var acceptedNames = model.ZipEntryFileNames ?? [model.FileName];

                var entry = archive.Entries.FirstOrDefault(e =>
                    acceptedNames.Any(n => string.Equals(Path.GetFileName(e.FullName), n, StringComparison.OrdinalIgnoreCase)));
                if (entry is null) continue;

                var targetPath = GetModelPath(model);
                var extractTmp = targetPath + ".extract.tmp";
                try
                {
                    entry.ExtractToFile(extractTmp, overwrite: true);
                    if (File.Exists(targetPath)) File.Replace(extractTmp, targetPath, null);
                    else File.Move(extractTmp, targetPath);
                }
                finally
                {
                    try { if (File.Exists(extractTmp)) File.Delete(extractTmp); } catch { }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through silently to individual Hugging Face mirror URLs
        }
        finally
        {
            try { if (File.Exists(zipTmpPath)) File.Delete(zipTmpPath); } catch { }
        }
    }

    private static async Task DownloadSingleFileAsync(
        HttpClient http,
        string url,
        string targetPath,
        string displayName,
        long approximateSizeMb,
        IProgress<(string ModelName, double Percent)>? progress,
        CancellationToken ct)
    {
        var tmpPath = targetPath + ".download.tmp";
        try
        {
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}) for {url}");
            }

            var totalBytes = resp.Content.Headers.ContentLength ?? (approximateSizeMb * 1024L * 1024L);
            await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (totalBytes > 0)
                    {
                        progress?.Report((displayName, Math.Clamp(received * 100.0 / totalBytes, 0, 100)));
                    }
                }
            }

            if (File.Exists(targetPath)) File.Replace(tmpPath, targetPath, null);
            else File.Move(tmpPath, targetPath);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }
}
