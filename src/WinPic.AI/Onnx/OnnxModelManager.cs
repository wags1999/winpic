using Microsoft.ML.OnnxRuntime;

namespace WinPic.AI.Onnx;

public sealed record OnnxModelDescriptor(
    string Key,
    string FileName,
    string DisplayName,
    string DownloadUrl,
    long ApproximateSizeMb);

/// <summary>
/// Manages local ONNX model storage (%LocalAppData%\WinPic\Models), DirectML GPU session creation
/// (with automatic CPU fallback), and optional on-demand model downloads.
/// </summary>
public sealed class OnnxModelManager
{
    public static readonly OnnxModelDescriptor FaceEmbedModel = new(
        "face_embed",
        "w600k_mbf.onnx",
        "ArcFace MobileFaceNet (Face Recognition)",
        "https://huggingface.co/public-data/insightface/resolve/main/models/buffalo_s/w600k_mbf.onnx",
        13);

    public static readonly OnnxModelDescriptor FaceDetectModel = new(
        "face_detect",
        "det_500m.onnx",
        "SCRFD-500M (Face Detection)",
        "https://huggingface.co/public-data/insightface/resolve/main/models/buffalo_s/det_500m.onnx",
        3);

    public static readonly OnnxModelDescriptor ClipVisionModel = new(
        "clip_vision",
        "clip_vision.onnx",
        "CLIP ViT-B/32 Vision Encoder",
        "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/onnx/vision_model_quantized.onnx",
        88);

    public static readonly OnnxModelDescriptor ClipTextModel = new(
        "clip_text",
        "clip_text.onnx",
        "CLIP ViT-B/32 Text Encoder",
        "https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/main/onnx/text_model_quantized.onnx",
        64);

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

    public static SessionOptions CreateDirectMlOrCpuSessionOptions()
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            EnableMemoryPattern = false // Required for DirectML
        };

        try
        {
            options.AppendExecutionProvider_DML(0);
        }
        catch
        {
            // Automatic fallback to CPU execution provider if DirectML adapter is unavailable
            options.EnableMemoryPattern = true;
        }

        return options;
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
            using var cpuOpts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                EnableMemoryPattern = true
            };
            return new InferenceSession(modelPath, cpuOpts);
        }
    }

    public async Task DownloadAllMissingModelsAsync(IProgress<(string ModelName, double Percent)>? progress = null, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WinPic/1.0");

        foreach (var model in AllModels)
        {
            if (IsModelInstalled(model)) continue;

            var targetPath = GetModelPath(model);
            var tmpPath = targetPath + ".download.tmp";

            using var resp = await http.GetAsync(model.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength ?? (model.ApproximateSizeMb * 1024L * 1024L);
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
                        progress?.Report((model.DisplayName, Math.Clamp(received * 100.0 / totalBytes, 0, 100)));
                    }
                }
            }

            if (File.Exists(targetPath)) File.Replace(tmpPath, targetPath, null);
            else File.Move(tmpPath, targetPath);
        }
    }
}
