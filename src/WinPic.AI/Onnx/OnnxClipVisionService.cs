using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using WinPic.Core.Models;

namespace WinPic.AI.Onnx;

/// <summary>
/// On-device CLIP ViT-B/32 zero-shot visual tagger running via ONNX Runtime + DirectML (with automatic CPU fallback).
/// Scores representative group thumbnails against the user's OWN existing library tags plus curated photo scene/event concepts.
/// </summary>
public sealed class OnnxClipVisionService : IDisposable
{
    private static readonly float[] ClipMean = [0.48145466f, 0.4578275f, 0.40821073f];
    private static readonly float[] ClipStd = [0.26862954f, 0.26130258f, 0.27577711f];

    private static readonly string[] BuiltInSceneConcepts =
    [
        "Beach", "Mountains", "Hiking", "Snow", "Sunset", "Forest", "Lake", "Ocean", "Park", "Garden",
        "Birthday", "Christmas", "Halloween", "Wedding", "Graduation", "Party", "Concert", "Sports", "Soccer", "Baseball",
        "Swimming", "Camping", "Road Trip", "City", "Restaurant", "Food", "Coffee", "Dog", "Cat", "Pets",
        "Baby", "Kids", "Family", "Friends", "Selfie", "Portrait", "Architecture", "Museum", "Zoo", "Amusement Park",
        "Indoors", "Outdoors", "Living Room", "Kitchen", "Dinner", "Holiday", "Winter", "Summer", "Night", "Flowers"
    ];

    private readonly OnnxModelManager _models;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly object _visionRunLock = new();
    private readonly object _textRunLock = new();
    private readonly ConcurrentDictionary<string, float[]> _textEmbeddingCache = new(StringComparer.OrdinalIgnoreCase);

    private InferenceSession? _visionSession;
    private InferenceSession? _textSession;
    private Dictionary<string, int>? _vocab;
    private int _fixedTextSeqLen = -1;
    private bool _disposed;

    public OnnxClipVisionService(OnnxModelManager models)
    {
        _models = models;
    }

    public bool IsReady => _models.AreClipModelsInstalled;

    public async Task<IReadOnlyList<SuggestionChip>> SuggestVisualTagsAsync(
        IReadOnlyList<byte[]> sampleThumbnails,
        IReadOnlyList<string> userLibraryTags,
        int maxTags = 5,
        CancellationToken ct = default)
    {
        if (!IsReady || sampleThumbnails.Count == 0) return [];
        if (!await EnsureLoadedAsync(ct).ConfigureAwait(false)) return [];

        // 1. Encode up to 3 sample thumbnails and average into a group visual centroid
        var imageEmbeddings = new List<float[]>(sampleThumbnails.Count);
        foreach (var bytes in sampleThumbnails.Take(3))
        {
            ct.ThrowIfCancellationRequested();
            var emb = TryEncodeImage(bytes);
            if (emb is not null) imageEmbeddings.Add(emb);
        }

        if (imageEmbeddings.Count == 0) return [];

        var dim = imageEmbeddings[0].Length;
        var centroid = new float[dim];
        foreach (var emb in imageEmbeddings)
        {
            if (emb.Length != dim) continue;
            for (var i = 0; i < dim; i++) centroid[i] += emb[i];
        }
        OnnxFaceRecognitionService.NormalizeL2(centroid);

        // 2. Build candidate label list: prioritize user's OWN tags + curated scene concepts
        var candidateMap = new Dictionary<string, (string PromptLabel, bool IsUserTag)>(StringComparer.OrdinalIgnoreCase);
        foreach (var userTag in userLibraryTags.Take(80))
        {
            var leaf = userTag.Split('/')[^1].Trim();
            if (leaf.Length >= 2)
            {
                candidateMap[userTag] = (leaf, true);
            }
        }
        foreach (var scene in BuiltInSceneConcepts)
        {
            if (!candidateMap.Values.Any(v => v.PromptLabel.Equals(scene, StringComparison.OrdinalIgnoreCase)))
            {
                candidateMap[scene] = (scene, false);
            }
        }

        // 3. Score cosine similarity between group centroid and each text prompt embedding
        var allScores = new List<(string Tag, float RawSim, float AdjustedScore, bool IsUserTag)>(candidateMap.Count);
        foreach (var (canonicalTag, (promptLabel, isUserTag)) in candidateMap)
        {
            ct.ThrowIfCancellationRequested();
            var textEmb = GetOrEncodeText($"a photo of {promptLabel.ToLowerInvariant()}");
            if (textEmb is null || textEmb.Length != dim) continue;

            var sim = OnnxFaceRecognitionService.CosineSimilarity(centroid, textEmb);
            // Slight preference boost (+0.02) for tags already in the user's own vocabulary
            var adjusted = sim + (isUserTag ? 0.02f : 0f);
            allScores.Add((canonicalTag, sim, adjusted, isUserTag));
        }

        if (allScores.Count == 0) return [];

        // Use both an absolute minimum (0.19) and relative margin over median to separate true matches from background noise
        allScores.Sort((a, b) => a.RawSim.CompareTo(b.RawSim));
        var median = allScores[allScores.Count / 2].RawSim;
        var dynamicFloor = Math.Max(0.19f, median + 0.025f);

        var filtered = allScores
            .Where(x => x.RawSim >= dynamicFloor)
            .OrderByDescending(x => x.AdjustedScore)
            .Take(maxTags)
            .ToList();

        // If the photo is subtle/indoor and nothing cleared dynamicFloor, still pick top 2 above 0.18 if they clearly beat median
        if (filtered.Count == 0)
        {
            filtered = allScores
                .Where(x => x.RawSim >= 0.18f && x.RawSim >= median + 0.015f)
                .OrderByDescending(x => x.AdjustedScore)
                .Take(2)
                .ToList();
        }

        return filtered
            .Select(x => new SuggestionChip(
                x.Tag,
                SuggestionSource.OnnxVision,
                Math.Clamp(0.55f + (x.RawSim - 0.18f) * 2.2f, 0.55f, 0.90f),
                x.IsUserTag ? $"CLIP visual match to your tag ({x.RawSim:F2})" : $"CLIP visual scene match ({x.RawSim:F2})"))
            .ToArray();
    }

    private async Task<bool> EnsureLoadedAsync(CancellationToken ct)
    {
        if (_visionSession is not null && _textSession is not null && _vocab is not null) return true;

        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_visionSession is not null && _textSession is not null && _vocab is not null) return true;
            if (!IsReady) return false;

            var vocabJson = await File.ReadAllTextAsync(_models.GetModelPath(OnnxModelManager.ClipVocabFile), ct).ConfigureAwait(false);
            _vocab = JsonSerializer.Deserialize<Dictionary<string, int>>(vocabJson) ?? new();

            _visionSession = OnnxModelManager.CreateSessionWithFallback(_models.GetModelPath(OnnxModelManager.ClipVisionModel));
            _textSession = OnnxModelManager.CreateSessionWithFallback(_models.GetModelPath(OnnxModelManager.ClipTextModel));

            if (_textSession.InputMetadata.TryGetValue("input_ids", out var idMeta) &&
                idMeta.Dimensions is { Length: >= 2 } dims && dims[1] > 0)
            {
                _fixedTextSeqLen = dims[1];
            }
            else
            {
                _fixedTextSeqLen = -1; // Dynamic sequence length
            }

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private float[]? TryEncodeImage(byte[] imageBytes)
    {
        if (_visionSession is null) return null;

        try
        {
            using var bitmap = SKBitmap.Decode(imageBytes);
            if (bitmap is null) return null;

            using var resized = bitmap.Resize(new SKImageInfo(224, 224, SKColorType.Bgra8888, SKAlphaType.Premul),
                new SKSamplingOptions(SKFilterMode.Linear));
            if (resized is null) return null;

            var tensor = new DenseTensor<float>([1, 3, 224, 224]);
            var pixels = resized.Pixels;
            for (var y = 0; y < 224; y++)
            {
                for (var x = 0; x < 224; x++)
                {
                    var px = pixels[y * 224 + x];
                    tensor[0, 0, y, x] = (px.Red / 255f - ClipMean[0]) / ClipStd[0];
                    tensor[0, 1, y, x] = (px.Green / 255f - ClipMean[1]) / ClipStd[1];
                    tensor[0, 2, y, x] = (px.Blue / 255f - ClipMean[2]) / ClipStd[2];
                }
            }

            var inputName = _visionSession.InputNames.Contains("pixel_values")
                ? "pixel_values"
                : _visionSession.InputNames[0];

            float[]? vec;
            lock (_visionRunLock)
            {
                using var results = _visionSession.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
                vec = ExtractProjectedEmbedding(results, preferredName: "image_embeds");
            }

            if (vec is null || vec.Length == 0) return null;
            OnnxFaceRecognitionService.NormalizeL2(vec);
            return vec;
        }
        catch
        {
            return null;
        }
    }

    private float[]? GetOrEncodeText(string prompt)
    {
        if (_textEmbeddingCache.TryGetValue(prompt, out var cached)) return cached;
        if (_textSession is null || _vocab is null) return null;

        try
        {
            var tokenList = new List<long>(16) { 49406 }; // <|startoftext|>
            var maxContentTokens = (_fixedTextSeqLen > 2 ? _fixedTextSeqLen : 77) - 2;

            foreach (var rawWord in prompt.Split([' ', '-', '_', '/', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (tokenList.Count - 1 >= maxContentTokens) break;
                var clean = rawWord.ToLowerInvariant();
                if (_vocab.TryGetValue(clean + "</w>", out var tokenId) || _vocab.TryGetValue(clean, out tokenId))
                {
                    tokenList.Add(tokenId);
                }
                else if (clean.EndsWith('s') && clean.Length > 3 &&
                         (_vocab.TryGetValue(clean[..^1] + "</w>", out tokenId) || _vocab.TryGetValue(clean[..^1], out tokenId)))
                {
                    tokenList.Add(tokenId);
                }
                else
                {
                    // Greedy longest-prefix subword fallback for OOV words
                    var offset = 0;
                    while (offset < clean.Length && tokenList.Count - 1 < maxContentTokens)
                    {
                        var matched = false;
                        for (var len = clean.Length - offset; len >= 1; len--)
                        {
                            var piece = clean.Substring(offset, len);
                            var key = offset + len == clean.Length ? piece + "</w>" : piece;
                            if (_vocab.TryGetValue(key, out var subId) || _vocab.TryGetValue(piece, out subId))
                            {
                                tokenList.Add(subId);
                                offset += len;
                                matched = true;
                                break;
                            }
                        }
                        if (!matched) offset++;
                    }
                }
            }

            tokenList.Add(49407); // <|endoftext|>

            var seqLen = _fixedTextSeqLen > 0 ? _fixedTextSeqLen : tokenList.Count;
            var ids = new long[seqLen];
            var mask = new long[seqLen];
            for (var i = 0; i < seqLen; i++)
            {
                if (i < tokenList.Count)
                {
                    ids[i] = tokenList[i];
                    mask[i] = 1;
                }
                else
                {
                    // CLIP pads with <|endoftext|> (49407), never 0 ('!')
                    ids[i] = 49407;
                    mask[i] = 0;
                }
            }

            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, [1, seqLen]))
            };
            if (_textSession.InputNames.Contains("attention_mask"))
            {
                inputs.Add(NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, [1, seqLen])));
            }

            float[]? vec;
            lock (_textRunLock)
            {
                using var results = _textSession.Run(inputs);
                vec = ExtractProjectedEmbedding(results, preferredName: "text_embeds");
            }

            if (vec is null || vec.Length == 0) return null;
            OnnxFaceRecognitionService.NormalizeL2(vec);
            _textEmbeddingCache[prompt] = vec;
            return vec;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Selects the projected CLIP embedding tensor ("image_embeds" / "text_embeds", shape [1, 512])
    /// rather than blindly taking results[0] (which in Xenova ONNX exports is often "last_hidden_state" [1, seq, hidden]).
    /// </summary>
    private static float[]? ExtractProjectedEmbedding(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results, string preferredName)
    {
        // 1. Exact preferred name match (Xenova Optimum exports: "image_embeds", "text_embeds")
        foreach (var r in results)
        {
            if (r.Name.Equals(preferredName, StringComparison.OrdinalIgnoreCase))
            {
                return r.AsEnumerable<float>().ToArray();
            }
        }

        // 2. Fallback: pick any 2D tensor [1, D] where D is typical CLIP projection dim (256..1024), preferring 512
        float[]? best2D = null;
        foreach (var r in results)
        {
            if (r.Value is Tensor<float> t && t.Rank == 2 && t.Dimensions[0] == 1 && t.Dimensions[1] is >= 256 and <= 1024)
            {
                var arr = t.ToArray();
                if (arr.Length == 512) return arr;
                best2D ??= arr;
            }
        }

        return best2D ?? results.LastOrDefault()?.AsEnumerable<float>().ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _visionSession?.Dispose();
        _textSession?.Dispose();
        _initLock.Dispose();
    }
}
