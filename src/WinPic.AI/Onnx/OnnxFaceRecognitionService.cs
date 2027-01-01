using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.AI.Onnx;

/// <summary>
/// On-device ONNX Runtime (DirectML GPU with automatic CPU fallback) face detection (SCRFD-500M)
/// and face recognition (ArcFace MobileFaceNet) engine.
/// Detects real faces in sample thumbnails, matches recognized people against SQLite People centroids,
/// and suggests Portrait / Group Photo / People tags when faces are detected.
/// </summary>
public sealed class OnnxFaceRecognitionService : IDisposable
{
    private readonly record struct DetectedFace(float X1, float Y1, float X2, float Y2, float Score);

    private readonly OnnxModelManager _models;
    private readonly ICatalogRepository _catalog;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly object _detectLock = new();
    private readonly object _embedLock = new();

    private InferenceSession? _detectSession;
    private InferenceSession? _embedSession;
    private int _detectSize = 640;
    private bool _disposed;

    public string ActiveProvider { get; private set; } = "Uninitialized";
    public string? LastError { get; private set; }

    public OnnxFaceRecognitionService(OnnxModelManager models, ICatalogRepository catalog)
    {
        _models = models;
        _catalog = catalog;
    }

    public bool IsReady => _models.AreFaceModelsInstalled;

    public async Task<IReadOnlyList<DetectedFaceWithEmbedding>> DetectAndEmbedFacesFromBgraAsync(
        DecodedImageBuffer image,
        float scoreThreshold = 0.40f,
        int maxFaces = 12,
        CancellationToken ct = default)
    {
        if (!IsReady || image.Width < 16 || image.Height < 16) return [];
        if (!await EnsureSessionsAsync(ct).ConfigureAwait(false)) return [];

        using var bitmap = new SKBitmap(new SKImageInfo(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        System.Runtime.InteropServices.Marshal.Copy(image.BgraPixels, 0, bitmap.GetPixels(), image.BgraPixels.Length);
        return DetectAndEmbedFromBitmap(bitmap, scoreThreshold, maxFaces, ct);
    }

    public async Task<IReadOnlyList<DetectedFaceWithEmbedding>> DetectAndEmbedFacesAsync(
        byte[] encodedImageBytes,
        float scoreThreshold = 0.40f,
        int maxFaces = 12,
        CancellationToken ct = default)
    {
        if (!IsReady || encodedImageBytes.Length == 0) return [];
        if (!await EnsureSessionsAsync(ct).ConfigureAwait(false)) return [];

        using var bitmap = SKBitmap.Decode(encodedImageBytes);
        if (bitmap is null || bitmap.Width < 16 || bitmap.Height < 16) return [];
        return DetectAndEmbedFromBitmap(bitmap, scoreThreshold, maxFaces, ct);
    }

    private IReadOnlyList<DetectedFaceWithEmbedding> DetectAndEmbedFromBitmap(
        SKBitmap bitmap,
        float scoreThreshold,
        int maxFaces,
        CancellationToken ct)
    {
        var faces = DetectFaces(bitmap, scoreThreshold);
        if (faces.Count == 0) return [];

        var results = new List<DetectedFaceWithEmbedding>(Math.Min(faces.Count, maxFaces));
        foreach (var face in faces.Take(maxFaces))
        {
            ct.ThrowIfCancellationRequested();
            var emb = _embedSession is not null ? TryComputeFaceEmbedding(bitmap, face) : null;
            var rx = Math.Clamp(face.X1 / bitmap.Width, 0f, 1f);
            var ry = Math.Clamp(face.Y1 / bitmap.Height, 0f, 1f);
            var rw = Math.Clamp((face.X2 - face.X1) / bitmap.Width, 0.01f, 1f - rx);
            var rh = Math.Clamp((face.Y2 - face.Y1) / bitmap.Height, 0.01f, 1f - ry);
            results.Add(new DetectedFaceWithEmbedding(rx, ry, rw, rh, face.Score, emb));
        }
        return results;
    }

    public async Task<IReadOnlyList<SuggestionChip>> RecognizeKnownPeopleAsync(
        IReadOnlyList<byte[]> sampleThumbnails,
        float similarityThreshold = 0.42f,
        CancellationToken ct = default)
    {
        if (!IsReady || sampleThumbnails.Count == 0) return [];
        if (!await EnsureSessionsAsync(ct).ConfigureAwait(false)) return [];

        var knownPeople = await _catalog.GetPeopleEmbeddingsAsync(ct).ConfigureAwait(false);
        var bestPersonScores = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

        var maxFacesInSinglePhoto = 0;
        var photosWithFaces = 0;

        foreach (var thumbBytes in sampleThumbnails)
        {
            ct.ThrowIfCancellationRequested();
            using var bitmap = SKBitmap.Decode(thumbBytes);
            if (bitmap is null || bitmap.Width < 16 || bitmap.Height < 16) continue;

            var faces = DetectFaces(bitmap, scoreThreshold: 0.48f);
            if (faces.Count == 0) continue;

            photosWithFaces++;
            if (faces.Count > maxFacesInSinglePhoto) maxFacesInSinglePhoto = faces.Count;

            if (knownPeople.Count > 0 && _embedSession is not null)
            {
                foreach (var face in faces.Take(4))
                {
                    ct.ThrowIfCancellationRequested();
                    var embedding = TryComputeFaceEmbedding(bitmap, face);
                    if (embedding is null) continue;

                    foreach (var person in knownPeople)
                    {
                        if (person.CentroidEmbedding.Length != embedding.Length) continue;
                        var sim = CosineSimilarity(embedding, person.CentroidEmbedding);
                        if (sim >= similarityThreshold &&
                            (!bestPersonScores.TryGetValue(person.DisplayName, out var prev) || sim > prev))
                        {
                            bestPersonScores[person.DisplayName] = sim;
                        }
                    }
                }
            }
        }

        var chips = new List<SuggestionChip>();

        foreach (var kv in bestPersonScores.OrderByDescending(k => k.Value))
        {
            chips.Add(new SuggestionChip(
                $"People/{kv.Key}",
                SuggestionSource.FaceRecognition,
                Math.Clamp(0.60f + kv.Value * 0.35f, 0.65f, 0.96f),
                $"Face match ({kv.Value:P0})"));
        }

        // Surface face detection signals even before specific People centroids are enrolled
        if (photosWithFaces > 0 && chips.Count == 0)
        {
            if (maxFacesInSinglePhoto >= 3)
            {
                chips.Add(new SuggestionChip(
                    "Group Photo",
                    SuggestionSource.FaceRecognition,
                    0.74f,
                    $"{maxFacesInSinglePhoto} faces detected by local Face AI"));
                chips.Add(new SuggestionChip(
                    "People",
                    SuggestionSource.FaceRecognition,
                    0.70f,
                    $"Faces detected in {photosWithFaces} sample photo(s)"));
            }
            else if (maxFacesInSinglePhoto == 2)
            {
                chips.Add(new SuggestionChip(
                    "People",
                    SuggestionSource.FaceRecognition,
                    0.72f,
                    $"2 faces detected by local Face AI"));
            }
            else
            {
                chips.Add(new SuggestionChip(
                    "Portrait",
                    SuggestionSource.FaceRecognition,
                    0.71f,
                    $"Face detected in {photosWithFaces} sample photo(s)"));
                chips.Add(new SuggestionChip(
                    "People",
                    SuggestionSource.FaceRecognition,
                    0.68f,
                    "Face detected by local Face AI"));
            }
        }

        return chips;
    }

    private async Task<bool> EnsureSessionsAsync(CancellationToken ct)
    {
        if (_detectSession is not null && _embedSession is not null) return true;

        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_detectSession is not null && _embedSession is not null) return true;
            if (!IsReady) return false;

            LastError = null;
            var detPath = _models.GetModelPath(OnnxModelManager.FaceDetectModel);
            var embPath = _models.GetModelPath(OnnxModelManager.FaceEmbedModel);

            // SCRFD det_500m.onnx uses dynamic spatial shapes that frequently fail at .Run() time on DirectML,
            // so we probe with a dummy tensor and automatically fall back to fast CPU execution (~18 ms/photo).
            var detProvider = "CPU";
            if (_detectSession is null)
            {
                var (detSess, prov, _) = OnnxModelManager.CreatePinnedDirectMlOrCpuSession(detPath, targetHeight: 640, targetWidth: 640);
                _detectSession = detSess;
                _detectSize = ResolveDetectSize(detSess);
                detProvider = prov;
            }

            var embProvider = "CPU";
            if (_embedSession is null)
            {
                var (embSess, prov, _) = OnnxModelManager.CreatePinnedDirectMlOrCpuSession(embPath, targetHeight: 112, targetWidth: 112);
                _embedSession = embSess;
                embProvider = prov;
            }
            ActiveProvider = detProvider == embProvider ? detProvider : $"{detProvider}/{embProvider}";

            return _detectSession is not null && _embedSession is not null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static int ResolveDetectSize(InferenceSession session)
    {
        var detInputName = session.InputNames[0];
        if (session.InputMetadata.TryGetValue(detInputName, out var meta) &&
            meta.Dimensions is { Length: >= 4 } dims && dims[2] > 0)
        {
            return dims[2];
        }
        // SCRFD-500M is natively calibrated for 640x640 (detects small & medium faces reliably)
        return 640;
    }

    /// <summary>
    /// Runs SCRFD-500M face detection across strides 8, 16, 32 (1 or 2 anchors/cell) and applies NMS.
    /// </summary>
    private List<DetectedFace> DetectFaces(SKBitmap bitmap, float scoreThreshold = 0.40f)
    {
        if (_detectSession is null) return [];

        try
        {
            var inputSize = _detectSize;
            var scale = Math.Min((float)inputSize / bitmap.Width, (float)inputSize / bitmap.Height);
            var scaledW = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
            var scaledH = Math.Max(1, (int)Math.Round(bitmap.Height * scale));

            using var canvasBmp = new SKBitmap(inputSize, inputSize, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(canvasBmp))
            {
                canvas.Clear(SKColors.Black);
                canvas.DrawBitmap(bitmap, new SKRect(0, 0, scaledW, scaledH));
            }

            var tensor = new DenseTensor<float>([1, 3, inputSize, inputSize]);
            var bgraLen = inputSize * inputSize * 4;
            var rawBgra = new byte[bgraLen];
            System.Runtime.InteropServices.Marshal.Copy(canvasBmp.GetPixels(), rawBgra, 0, bgraLen);
            var planeSize = inputSize * inputSize;
            var tensorBuf = tensor.Buffer.Span;
            const float inv128 = 1f / 128f;
            for (var i = 0; i < planeSize; i++)
            {
                var off = i * 4;
                tensorBuf[i] = (rawBgra[off + 2] - 127.5f) * inv128;                 // R
                tensorBuf[planeSize + i] = (rawBgra[off + 1] - 127.5f) * inv128;     // G
                tensorBuf[planeSize * 2 + i] = (rawBgra[off] - 127.5f) * inv128;     // B
            }

            var inputName = _detectSession.InputNames[0];
            var scoreTensors = new List<(int AnchorCount, float[] Data)>();
            var bboxTensors = new List<(int AnchorCount, float[] Data)>();

            lock (_detectLock)
            {
                using var results = _detectSession.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
                foreach (var r in results)
                {
                    if (r.Value is not Tensor<float> t) continue;
                    var dims = t.Dimensions;
                    if (dims.Length == 0) continue;

                    int anchorCount;
                    int lastDim;
                    if (dims.Length == 1)
                    {
                        anchorCount = dims[0];
                        lastDim = 1;
                    }
                    else if (dims.Length == 2)
                    {
                        anchorCount = dims[0];
                        lastDim = dims[1];
                    }
                    else
                    {
                        anchorCount = dims[1];
                        lastDim = dims[^1];
                    }

                    if (lastDim == 1)
                    {
                        scoreTensors.Add((anchorCount, t.ToArray()));
                    }
                    else if (lastDim == 4)
                    {
                        bboxTensors.Add((anchorCount, t.ToArray()));
                    }
                }
            }

            if (scoreTensors.Count == 0 || bboxTensors.Count == 0)
            {
                LastError = $"Unexpected SCRFD output tensors (scores={scoreTensors.Count}, bboxes={bboxTensors.Count}).";
                return [];
            }

            int[] strides = [8, 16, 32];
            var rawDetections = new List<DetectedFace>();

            foreach (var stride in strides)
            {
                var gridW = inputSize / stride;
                var gridH = inputSize / stride;
                var cells = gridW * gridH;

                // Support both 2-anchor (buffalo_s SCRFD-500M) and 1-anchor variants cleanly
                var scoreEntry = scoreTensors.FirstOrDefault(s => s.AnchorCount == cells * 2);
                var bboxEntry = bboxTensors.FirstOrDefault(b => b.AnchorCount == cells * 2);
                var anchorsPerCell = 2;

                if (scoreEntry.Data is null || bboxEntry.Data is null)
                {
                    scoreEntry = scoreTensors.FirstOrDefault(s => s.AnchorCount == cells);
                    bboxEntry = bboxTensors.FirstOrDefault(b => b.AnchorCount == cells);
                    anchorsPerCell = 1;
                }
                if (scoreEntry.Data is null || bboxEntry.Data is null) continue;

                var expectedAnchors = cells * anchorsPerCell;
                var scores = scoreEntry.Data;
                var bboxes = bboxEntry.Data;

                for (var idx = 0; idx < expectedAnchors; idx++)
                {
                    var score = scores[idx];
                    if (score < scoreThreshold) continue;

                    var cellIdx = idx / anchorsPerCell;
                    var gy = cellIdx / gridW;
                    var gx = cellIdx % gridW;
                    var cx = gx * stride;
                    var cy = gy * stride;

                    var bOff = idx * 4;
                    var x1 = Math.Clamp((cx - bboxes[bOff + 0] * stride) / scale, 0, bitmap.Width);
                    var y1 = Math.Clamp((cy - bboxes[bOff + 1] * stride) / scale, 0, bitmap.Height);
                    var x2 = Math.Clamp((cx + bboxes[bOff + 2] * stride) / scale, 0, bitmap.Width);
                    var y2 = Math.Clamp((cy + bboxes[bOff + 3] * stride) / scale, 0, bitmap.Height);

                    if (x2 - x1 >= 8 && y2 - y1 >= 8)
                    {
                        rawDetections.Add(new DetectedFace(x1, y1, x2, y2, score));
                    }
                }
            }

            return ApplyNms(rawDetections, iouThreshold: 0.40f);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return [];
        }
    }

    private float[]? TryComputeFaceEmbedding(SKBitmap sourceBitmap, DetectedFace face)
    {
        if (_embedSession is null) return null;

        try
        {
            // Expand detected face box by 20% margin and make square for ArcFace 112x112
            var w = face.X2 - face.X1;
            var h = face.Y2 - face.Y1;
            var cx = (face.X1 + face.X2) * 0.5f;
            var cy = (face.Y1 + face.Y2) * 0.5f;
            var side = Math.Max(w, h) * 1.2f;

            var left = (int)Math.Clamp(cx - side * 0.5f, 0, sourceBitmap.Width - 1);
            var top = (int)Math.Clamp(cy - side * 0.5f, 0, sourceBitmap.Height - 1);
            var right = (int)Math.Clamp(cx + side * 0.5f, left + 1, sourceBitmap.Width);
            var bottom = (int)Math.Clamp(cy + side * 0.5f, top + 1, sourceBitmap.Height);

            using var resized = new SKBitmap(112, 112, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(resized))
            {
                canvas.DrawBitmap(sourceBitmap, new SKRect(left, top, right, bottom), new SKRect(0, 0, 112, 112));
            }

            var inputName = _embedSession.InputNames[0];
            var tensor = new DenseTensor<float>([1, 3, 112, 112]);
            var pixels = resized.Pixels;

            for (var y = 0; y < 112; y++)
            {
                for (var x = 0; x < 112; x++)
                {
                    var px = pixels[y * 112 + x];
                    tensor[0, 0, y, x] = (px.Red - 127.5f) / 128.0f;
                    tensor[0, 1, y, x] = (px.Green - 127.5f) / 128.0f;
                    tensor[0, 2, y, x] = (px.Blue - 127.5f) / 128.0f;
                }
            }

            float[] raw;
            lock (_embedLock)
            {
                using var results = _embedSession.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
                raw = results[0].AsEnumerable<float>().ToArray();
            }

            NormalizeL2(raw);
            return raw;
        }
        catch
        {
            return null;
        }
    }

    private static List<DetectedFace> ApplyNms(List<DetectedFace> dets, float iouThreshold)
    {
        if (dets.Count <= 1) return dets;
        dets.Sort((a, b) => b.Score.CompareTo(a.Score));

        var kept = new List<DetectedFace>();
        foreach (var cand in dets)
        {
            var suppressed = false;
            foreach (var k in kept)
            {
                if (ComputeIoU(cand, k) > iouThreshold)
                {
                    suppressed = true;
                    break;
                }
            }
            if (!suppressed) kept.Add(cand);
        }
        return kept;
    }

    private static float ComputeIoU(DetectedFace a, DetectedFace b)
    {
        var ix1 = Math.Max(a.X1, b.X1);
        var iy1 = Math.Max(a.Y1, b.Y1);
        var ix2 = Math.Min(a.X2, b.X2);
        var iy2 = Math.Min(a.Y2, b.Y2);
        var inter = Math.Max(0, ix2 - ix1) * Math.Max(0, iy2 - iy1);
        if (inter <= 0) return 0f;
        var areaA = Math.Max(0, a.X2 - a.X1) * Math.Max(0, a.Y2 - a.Y1);
        var areaB = Math.Max(0, b.X2 - b.X1) * Math.Max(0, b.Y2 - b.Y1);
        return inter / Math.Max(1e-6f, areaA + areaB - inter);
    }

    internal static void NormalizeL2(float[] vector)
    {
        double sumSq = 0;
        for (var i = 0; i < vector.Length; i++) sumSq += vector[i] * vector[i];
        var norm = (float)Math.Sqrt(sumSq);
        if (norm > 1e-6f)
        {
            for (var i = 0; i < vector.Length; i++) vector[i] /= norm;
        }
    }

    internal static float CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0f;
        float dot = 0;
        for (var i = 0; i < a.Length; i++) dot += a[i] * b[i];
        return dot;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _detectSession?.Dispose();
        _embedSession?.Dispose();
        _initLock.Dispose();
    }
}
