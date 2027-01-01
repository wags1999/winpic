using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using SkiaSharp;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.AI.Onnx;

/// <summary>
/// Phase 4 People Tagging & Face Clustering orchestrator:
/// Decodes photos (including HEIC, AVIF, RAW via WIC + JPEG/PNG/WebP via Skia) directly to upright BGRA,
/// runs SCRFD-500M + ArcFace (verified DirectML with automatic CPU fallback),
/// suggests matches against known People centroids, clusters unknown faces by cosine similarity,
/// and produces cropped face avatar thumbnails (supporting HEIC & RAW via WIC).
/// </summary>
public sealed class PeopleTaggingService : IPeopleTaggingService
{
    private readonly OnnxFaceRecognitionService _faceAi;
    private readonly ICatalogRepository _catalog;
    private readonly IImageDecoder _decoder;

    public PeopleTaggingService(
        OnnxFaceRecognitionService faceAi,
        ICatalogRepository catalog,
        IImageDecoder decoder)
    {
        _faceAi = faceAi;
        _catalog = catalog;
        _decoder = decoder;
    }

    public bool IsFaceAiReady => _faceAi.IsReady;
    public string? LastDiagnosticError => _faceAi.LastError;
    public string ActiveProvider => _faceAi.ActiveProvider;

    public async Task<IReadOnlyList<FaceRegionItem>> ScanSinglePhotoAsync(
        int mediaId,
        string filePath,
        MediaType mediaType,
        CancellationToken ct = default)
    {
        var (faces, _) = await ScanSinglePhotoInternalAsync(mediaId, filePath, mediaType, ct).ConfigureAwait(false);
        return faces;
    }

    private async Task<(IReadOnlyList<FaceRegionItem> Faces, bool DecodedOk)> ScanSinglePhotoInternalAsync(
        int mediaId,
        string filePath,
        MediaType mediaType,
        CancellationToken ct)
    {
        if (!IsFaceAiReady || mediaType == MediaType.Video || !File.Exists(filePath))
        {
            return (await _catalog.GetFaceRegionsForMediaAsync(mediaId, ct).ConfigureAwait(false), false);
        }

        // Decode directly via WIC/Skia to upright 640px BGRA (matches SCRFD's native 640x640 input with 2.25x less work!)
        var bgra = await _decoder.DecodeBgraAsync(filePath, mediaType, maxEdgePx: 640, ct).ConfigureAwait(false);
        if (bgra is null || bgra.Width < 16 || bgra.Height < 16)
        {
            return (await _catalog.GetFaceRegionsForMediaAsync(mediaId, ct).ConfigureAwait(false), false);
        }

        var mediaItem = await _catalog.GetMediaByIdAsync(mediaId, ct).ConfigureAwait(false);
        var photoDateTicks = mediaItem is not null
            ? (mediaItem.DateTakenUtcTicks > 0 ? mediaItem.DateTakenUtcTicks : mediaItem.FileModifiedUtcTicks)
            : 0L;

        return await ProcessDecodedPhotoForFacesAsync(mediaId, filePath, photoDateTicks, bgra, knownPeople: null, ct).ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<FaceRegionItem> Faces, bool DecodedOk)> ProcessDecodedPhotoForFacesAsync(
        int mediaId,
        string filePath,
        long photoDateUtcTicks,
        DecodedImageBuffer bgra,
        IReadOnlyList<PersonEmbeddingRecord>? knownPeople,
        CancellationToken ct)
    {
        var detected = await _faceAi.DetectAndEmbedFacesFromBgraAsync(bgra, scoreThreshold: 0.40f, maxFaces: 12, ct).ConfigureAwait(false);

        // If ONNX session/inference failed with an error, do NOT mark FacesScanned = 1 so the user can retry after fixing
        if (!string.IsNullOrEmpty(_faceAi.LastError) && detected.Count == 0)
        {
            return (await _catalog.GetFaceRegionsForMediaAsync(mediaId, ct).ConfigureAwait(false), true);
        }

        knownPeople ??= await _catalog.GetPeopleEmbeddingsAsync(ct).ConfigureAwait(false);
        var regions = new List<FaceRegionItem>(detected.Count);
        foreach (var d in detected)
        {
            int? matchedPersonId = null;
            string matchedName = string.Empty;

            if (d.Embedding is { Length: > 0 } && knownPeople.Count > 0)
            {
                var (pid, pname, _) = MatchFaceToKnownPeople(d.Embedding, photoDateUtcTicks, knownPeople, minThreshold: 0.56f);
                if (pid.HasValue && !string.IsNullOrWhiteSpace(pname))
                {
                    matchedPersonId = pid;
                    matchedName = pname;
                }
            }

            regions.Add(new FaceRegionItem
            {
                MediaId = mediaId,
                PersonId = matchedPersonId,
                PersonName = matchedName,
                RectX = d.RectX,
                RectY = d.RectY,
                RectW = d.RectW,
                RectH = d.RectH,
                Confidence = d.Confidence,
                IsConfirmed = false,
                Embedding = d.Embedding,
                MediaFilePath = filePath,
                DateTakenUtcTicks = photoDateUtcTicks
            });
        }

        await _catalog.SaveDetectedFacesForMediaAsync(mediaId, regions, ct).ConfigureAwait(false);
        return (await _catalog.GetFaceRegionsForMediaAsync(mediaId, ct).ConfigureAwait(false), true);
    }

    public async Task<(int Scanned, int FacesFound, int DecodeFailed)> ScanLibraryPendingAsync(
        IProgress<FaceScanProgress>? progress = null,
        bool resetAllFirst = false,
        CancellationToken ct = default)
    {
        if (!IsFaceAiReady) return (0, 0, 0);

        if (resetAllFirst)
        {
            await _catalog.ResetFaceScanStateAsync(ct).ConfigureAwait(false);
        }

        var total = await _catalog.GetUnscannedPhotoCountForFacesAsync(ct).ConfigureAwait(false);
        var scanned = 0;
        var facesFound = 0;
        var decodeFailed = 0;
        var attemptedInRun = new HashSet<int>();
        var knownPeople = await _catalog.GetPeopleEmbeddingsAsync(ct).ConfigureAwait(false);
        var decodeConcurrency = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        var sw = Stopwatch.StartNew();
        var rateWindow = new Queue<(int Count, double Sec)>();
        rateWindow.Enqueue((0, 0.0));

        (double Rate, TimeSpan? Eta) ComputeRateAndEta(int curScanned, int curTotal)
        {
            var elapsed = sw.Elapsed.TotalSeconds;
            if (curScanned < 3 || elapsed < 0.35) return (0, null);

            rateWindow.Enqueue((curScanned, elapsed));
            while (rateWindow.Count > 2 && (curScanned - rateWindow.Peek().Count > 40 || elapsed - rateWindow.Peek().Sec > 8.0))
            {
                rateWindow.Dequeue();
            }

            var oldest = rateWindow.Peek();
            var dt = elapsed - oldest.Sec;
            var dc = curScanned - oldest.Count;
            var rollingRate = dt >= 0.3 ? dc / dt : 0;
            var overallRate = curScanned / elapsed;
            var rate = rollingRate > 0 ? (rollingRate * 0.65 + overallRate * 0.35) : overallRate;
            if (rate <= 0.001) return (0, null);

            var remainingPhotos = Math.Max(0, curTotal - curScanned);
            return (rate, TimeSpan.FromSeconds(remainingPhotos / rate));
        }

        while (!ct.IsCancellationRequested)
        {
            var batch = await _catalog.GetUnscannedPhotosForFacesAsync(limit: 500, ct).ConfigureAwait(false);
            var remaining = batch.Where(item => attemptedInRun.Add(item.MediaId)).ToList();
            if (remaining.Count == 0) break;

            // Pipelined parallel WIC/Skia decoding -> continuous DirectML GPU / ONNX inference
            // Keeps the GPU fed continuously instead of idling during sequential HEIC decodes!
            var channel = Channel.CreateBounded<(int MediaId, string FilePath, long DateTakenUtcTicks, DecodedImageBuffer? Bgra)>(
                new BoundedChannelOptions(decodeConcurrency * 3)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait
                });

            var producerTask = Task.Run(async () =>
            {
                try
                {
                    await Parallel.ForEachAsync(
                        remaining,
                        new ParallelOptions { MaxDegreeOfParallelism = decodeConcurrency, CancellationToken = ct },
                        async (item, innerCt) =>
                        {
                            DecodedImageBuffer? bgra = null;
                            try
                            {
                                if (File.Exists(item.FilePath))
                                {
                                    bgra = await _decoder.DecodeBgraAsync(item.FilePath, item.MediaType, maxEdgePx: 640, innerCt).ConfigureAwait(false);
                                }
                            }
                            catch (OperationCanceledException) { throw; }
                            catch { }

                            await channel.Writer.WriteAsync((item.MediaId, item.FilePath, item.DateTakenUtcTicks, bgra), innerCt).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                }
                finally
                {
                    channel.Writer.TryComplete();
                }
            }, ct);

            await foreach (var (mediaId, filePath, dateTakenUtcTicks, bgra) in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                var fileName = Path.GetFileName(filePath);
                var effectiveTotal = Math.Max(total, scanned + 1);
                var (rate, eta) = ComputeRateAndEta(scanned, effectiveTotal);
                progress?.Report(new FaceScanProgress(scanned, effectiveTotal, facesFound, fileName, rate, eta));

                try
                {
                    if (bgra is null || bgra.Width < 16 || bgra.Height < 16)
                    {
                        decodeFailed++;
                    }
                    else
                    {
                        var (found, _) = await ProcessDecodedPhotoForFacesAsync(mediaId, filePath, dateTakenUtcTicks, bgra, knownPeople, ct).ConfigureAwait(false);
                        facesFound += found.Count;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    decodeFailed++;
                }

                scanned++;
            }

            await producerTask.ConfigureAwait(false);
        }

        var finalRate = sw.Elapsed.TotalSeconds > 0.1 ? scanned / sw.Elapsed.TotalSeconds : 0;
        progress?.Report(new FaceScanProgress(scanned, Math.Max(total, scanned), facesFound, "Complete", finalRate, TimeSpan.Zero));
        return (scanned, facesFound, decodeFailed);
    }

    public async Task<int> RematchAllUnconfirmedSuggestionsAsync(CancellationToken ct = default)
    {
        var unconfirmed = await _catalog.GetUnconfirmedFaceRegionsAsync(limit: 50000, ct).ConfigureAwait(false);
        if (unconfirmed.Count == 0) return 0;

        var knownPeople = await _catalog.GetPeopleEmbeddingsAsync(ct).ConfigureAwait(false);
        var updates = await Task.Run(() =>
        {
            var list = new List<(int FaceId, int? PersonId)>();
            foreach (var face in unconfirmed)
            {
                int? newPid = null;
                if (face.Embedding is { Length: > 0 } && knownPeople.Count > 0)
                {
                    var (matchedPid, _, _) = MatchFaceToKnownPeople(face.Embedding, face.DateTakenUtcTicks, knownPeople, minThreshold: 0.54f);
                    newPid = matchedPid;
                }
                else if (face.PersonId.HasValue)
                {
                    // Even without an embedding, drop impossible pre-birth suggestions
                    var rec = knownPeople.FirstOrDefault(p => p.PersonId == face.PersonId.Value);
                    if (rec is null || !IsBeforePersonBirth(face.DateTakenUtcTicks, rec.BirthUtcTicks))
                    {
                        newPid = face.PersonId;
                    }
                }

                if (newPid != face.PersonId)
                {
                    list.Add((face.FaceId, newPid));
                }
            }
            return list;
        }, ct).ConfigureAwait(false);

        if (updates.Count > 0)
        {
            await _catalog.BulkUpdateUnconfirmedFaceSuggestionsAsync(updates, ct).ConfigureAwait(false);
        }
        return updates.Count;
    }

    /// <summary>
    /// Returns true when the photo was clearly taken before the person was born (allowing a 14-day tolerance for camera clock drift).
    /// </summary>
    public static bool IsBeforePersonBirth(long photoDateUtcTicks, long? birthUtcTicks)
    {
        if (!birthUtcTicks.HasValue || birthUtcTicks.Value <= 0 || photoDateUtcTicks <= 0) return false;
        const long toleranceTicks = TimeSpan.TicksPerDay * 14;
        return photoDateUtcTicks < (birthUtcTicks.Value - toleranceTicks);
    }

    /// <summary>
    /// Date-aware and era-aware face matching against Named People:
    /// 1) Hard-excludes any person not yet born when the photo was taken (using optional BirthUtcTicks).
    /// 2) Uses per-5-year Era Centroids when available so a mother's 2002 baby photos don't confuse her 2025 adult appearance
    ///    with her daughter's 2025 baby photos, while gently penalizing matches whose only confirmed photos are decades away.
    /// </summary>
    public static (int? PersonId, string? PersonName, float Score) MatchFaceToKnownPeople(
        float[] embedding,
        long photoDateUtcTicks,
        IReadOnlyList<PersonEmbeddingRecord> knownPeople,
        float minThreshold = 0.50f)
    {
        if (embedding.Length == 0 || knownPeople.Count == 0) return (null, null, 0f);

        int? photoEra = null;
        if (photoDateUtcTicks > 0)
        {
            try
            {
                var y = new DateTime(photoDateUtcTicks, DateTimeKind.Utc).Year;
                if (y >= 1850 && y <= 2150) photoEra = y / 5;
            }
            catch { }
        }

        int? bestPersonId = null;
        string? bestPersonName = null;
        float bestScore = minThreshold;

        foreach (var p in knownPeople)
        {
            if (p.CentroidEmbedding.Length != embedding.Length) continue;
            if (IsBeforePersonBirth(photoDateUtcTicks, p.BirthUtcTicks)) continue;

            var overallSim = OnnxFaceRecognitionService.CosineSimilarity(embedding, p.CentroidEmbedding);
            var score = overallSim;

            if (photoEra.HasValue && p.EraCentroids is { Count: > 0 } eras)
            {
                PersonEraCentroid? closestEra = null;
                var minEraGap = int.MaxValue;
                float bestAnyEraSim = overallSim;

                foreach (var era in eras)
                {
                    if (era.CentroidEmbedding.Length != embedding.Length) continue;
                    var gap = Math.Abs(era.EraBucket - photoEra.Value);
                    if (gap < minEraGap)
                    {
                        minEraGap = gap;
                        closestEra = era;
                    }
                    var es = OnnxFaceRecognitionService.CosineSimilarity(embedding, era.CentroidEmbedding);
                    if (es > bestAnyEraSim) bestAnyEraSim = es;
                }

                if (closestEra is not null)
                {
                    var closestSim = OnnxFaceRecognitionService.CosineSimilarity(embedding, closestEra.CentroidEmbedding);
                    if (minEraGap == 0)
                    {
                        // Exact same 5-year era: prioritize how the person actually looked in THIS era (e.g. 2025 adult vs 2025 baby!)
                        score = (closestSim * 0.78f + overallSim * 0.22f) + 0.045f;
                    }
                    else if (minEraGap == 1)
                    {
                        // Adjacent 5-year era: mild boost
                        score = Math.Max(overallSim, closestSim) + 0.015f;
                    }
                    else
                    {
                        // Only confirmed in distant eras (10+ years away): apply gentle temporal distance penalty
                        var penalty = Math.Min(0.10f, (minEraGap - 1) * 0.03f);
                        score = bestAnyEraSim - penalty;
                    }
                }
            }

            if (score >= bestScore)
            {
                bestScore = score;
                bestPersonId = p.PersonId;
                bestPersonName = p.DisplayName;
            }
        }

        return (bestPersonId, bestPersonName, bestPersonId.HasValue ? Math.Clamp(bestScore, 0f, 1f) : 0f);
    }

    public async Task<IReadOnlyList<FaceClusterSummary>> GetUnconfirmedClustersAsync(
        float similarityThreshold = 0.52f,
        CancellationToken ct = default)
    {
        var unconfirmed = await _catalog.GetUnconfirmedFaceRegionsAsync(limit: 20000, ct).ConfigureAwait(false);
        if (unconfirmed.Count == 0) return [];

        var knownPeople = await _catalog.GetPeopleEmbeddingsAsync(ct).ConfigureAwait(false);
        return await Task.Run(() => ClusterFacesByEmbedding(unconfirmed, knownPeople, similarityThreshold), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fast full-library clustering:
    /// 1) Groups all unconfirmed faces already AI-matched to a known PersonId directly in O(N) so all suggested
    ///    matches for a named person appear together (never fragmented into small slices).
    /// 2) Runs greedy centroid cosine-similarity clustering on truly unknown faces (PersonId == null).
    /// 3) Selects up to 20 diverse sample faces per cluster for instant visual verification.
    /// </summary>
    public static IReadOnlyList<FaceClusterSummary> ClusterFacesByEmbedding(
        IReadOnlyList<FaceRegionItem> faces,
        IReadOnlyList<PersonEmbeddingRecord> knownPeople,
        float similarityThreshold = 0.52f)
    {
        var result = new List<FaceClusterSummary>();
        var clusterId = 1;

        var knownById = knownPeople.ToDictionary(p => p.PersonId);
        var suggestedBuckets = new Dictionary<string, (List<FaceRegionItem> Faces, double SimSum, int SimCount)>(StringComparer.OrdinalIgnoreCase);
        var unknownFaces = new List<FaceRegionItem>();

        void AddToSuggestedBucket(string personName, FaceRegionItem face, float sim)
        {
            if (!suggestedBuckets.TryGetValue(personName, out var bucket))
            {
                bucket = (new List<FaceRegionItem>(), 0d, 0);
            }
            bucket.Faces.Add(face);
            if (sim > 0f)
            {
                bucket.SimSum += sim;
                bucket.SimCount++;
            }
            suggestedBuckets[personName] = bucket;
        }

        // 1. Direct O(N * K) assignment of all pre-matched faces AND any unconfirmed faces matching current Named People
        //    using Birth Date exclusion + 5-Year Era Centroids so every named person gets ONE unified, date-accurate group!
        foreach (var face in faces)
        {
            if (face.PersonId.HasValue && !string.IsNullOrWhiteSpace(face.PersonName))
            {
                knownById.TryGetValue(face.PersonId.Value, out var existingRec);
                var preBirthStale = existingRec is not null && IsBeforePersonBirth(face.DateTakenUtcTicks, existingRec.BirthUtcTicks);

                if (!preBirthStale)
                {
                    // If we have an embedding & multiple people with era/date info, re-verify against date-aware matcher
                    // so stale cross-generation suggestions (e.g. 2002 baby vs 2025 baby) automatically land on the right person!
                    if (face.Embedding is { Length: > 0 } preEmb && knownPeople.Count > 0)
                    {
                        var (bestPid, bestName, bestScore) = MatchFaceToKnownPeople(preEmb, face.DateTakenUtcTicks, knownPeople, minThreshold: 0.48f);
                        if (bestPid.HasValue && !string.IsNullOrWhiteSpace(bestName))
                        {
                            AddToSuggestedBucket(bestName, face, bestScore);
                            continue;
                        }
                    }

                    float sim = 0f;
                    if (existingRec is not null &&
                        face.Embedding is { Length: > 0 } emb &&
                        emb.Length == existingRec.CentroidEmbedding.Length)
                    {
                        sim = OnnxFaceRecognitionService.CosineSimilarity(emb, existingRec.CentroidEmbedding);
                    }
                    AddToSuggestedBucket(face.PersonName, face, sim);
                    continue;
                }
                // Otherwise fall through to date-aware matching against other eligible people!
            }

            // Match unknown (or evicted pre-birth) faces directly against latest Named People using Birth Date + Era Centroids
            if (face.Embedding is { Length: > 0 } unkEmb && knownPeople.Count > 0)
            {
                var (bestPid, bestPersonName, bestSim) = MatchFaceToKnownPeople(unkEmb, face.DateTakenUtcTicks, knownPeople, minThreshold: 0.50f);
                if (bestPid.HasValue && !string.IsNullOrWhiteSpace(bestPersonName))
                {
                    AddToSuggestedBucket(bestPersonName, face, bestSim);
                    continue;
                }
            }

            unknownFaces.Add(face);
        }

        // 2. Greedy centroid cosine-similarity clustering on truly unknown faces (capped at 4,000 highest-confidence for snappy UI)
        var clusters = new List<(List<FaceRegionItem> Members, float[]? Centroid)>();
        foreach (var face in unknownFaces.Take(4000))
        {
            if (face.Embedding is not { Length: > 0 } emb)
            {
                clusters.Add(([face], null));
                continue;
            }

            var bestIdx = -1;
            var bestSim = similarityThreshold;
            for (var c = 0; c < clusters.Count; c++)
            {
                var centroid = clusters[c].Centroid;
                if (centroid is null || centroid.Length != emb.Length) continue;
                var sim = OnnxFaceRecognitionService.CosineSimilarity(emb, centroid);
                if (sim >= bestSim)
                {
                    bestSim = sim;
                    bestIdx = c;
                }
            }

            if (bestIdx >= 0)
            {
                var entry = clusters[bestIdx];
                entry.Members.Add(face);
                // Fast incremental centroid update (O(dim) instead of rescanning every member!)
                var dim = emb.Length;
                var prev = entry.Centroid!;
                var n = entry.Members.Count;
                var updated = new float[dim];
                var oldWeight = (n - 1f) / n;
                var newWeight = 1f / n;
                for (var i = 0; i < dim; i++)
                {
                    updated[i] = prev[i] * oldWeight + emb[i] * newWeight;
                }
                OnnxFaceRecognitionService.NormalizeL2(updated);
                clusters[bestIdx] = (entry.Members, updated);
            }
            else
            {
                var copy = (float[])emb.Clone();
                OnnxFaceRecognitionService.NormalizeL2(copy);
                clusters.Add(([face], copy));
            }
        }

        // 3. Second-pass centroid consolidation: merge fragmented unknown clusters whose centroids closely match
        var mergeThreshold = Math.Max(0.48f, similarityThreshold - 0.04f);
        clusters.Sort((a, b) => b.Members.Count.CompareTo(a.Members.Count));
        var consolidated = new List<(List<FaceRegionItem> Members, float[]? Centroid)>(clusters.Count);
        foreach (var candidate in clusters)
        {
            if (candidate.Centroid is null)
            {
                consolidated.Add(candidate);
                continue;
            }

            var mergeIdx = -1;
            var bestMergeSim = mergeThreshold;
            for (var i = 0; i < consolidated.Count; i++)
            {
                var targetCentroid = consolidated[i].Centroid;
                if (targetCentroid is null || targetCentroid.Length != candidate.Centroid.Length) continue;
                var sim = OnnxFaceRecognitionService.CosineSimilarity(candidate.Centroid, targetCentroid);
                if (sim >= bestMergeSim)
                {
                    bestMergeSim = sim;
                    mergeIdx = i;
                }
            }

            if (mergeIdx >= 0)
            {
                var target = consolidated[mergeIdx];
                var prevCount = target.Members.Count;
                var addCount = candidate.Members.Count;
                var totalCount = prevCount + addCount;
                var dim = candidate.Centroid.Length;
                var mergedCentroid = new float[dim];
                var wPrev = (float)prevCount / totalCount;
                var wAdd = (float)addCount / totalCount;
                for (var d = 0; d < dim; d++)
                {
                    mergedCentroid[d] = target.Centroid![d] * wPrev + candidate.Centroid[d] * wAdd;
                }
                OnnxFaceRecognitionService.NormalizeL2(mergedCentroid);
                target.Members.AddRange(candidate.Members);
                consolidated[mergeIdx] = (target.Members, mergedCentroid);
            }
            else
            {
                consolidated.Add(candidate);
            }
        }

        // 4. Match consolidated unknown cluster centroids against knownPeople (using median cluster date so pre-birth people are excluded!);
        //    merge any matches directly into suggestedBuckets!
        var trulyUnknownClusters = new List<List<FaceRegionItem>>();
        foreach (var (members, centroid) in consolidated)
        {
            string? suggestedName = null;
            float suggestedConf = 0f;

            if (centroid is not null && knownPeople.Count > 0)
            {
                var datedTicks = members.Where(m => m.DateTakenUtcTicks > 0).Select(m => m.DateTakenUtcTicks).OrderBy(t => t).ToList();
                var medianTicks = datedTicks.Count > 0 ? datedTicks[datedTicks.Count / 2] : 0L;
                var (pid, pname, score) = MatchFaceToKnownPeople(centroid, medianTicks, knownPeople, minThreshold: 0.48f);
                if (pid.HasValue && !string.IsNullOrWhiteSpace(pname))
                {
                    suggestedName = pname;
                    suggestedConf = score;
                }
            }

            if (suggestedName is not null)
            {
                foreach (var m in members)
                {
                    AddToSuggestedBucket(suggestedName, m, suggestedConf);
                }
            }
            else
            {
                trulyUnknownClusters.Add(members);
            }
        }

        // 5. Emit ONE unified cluster per suggested person, followed by truly unknown clusters
        foreach (var (personName, bucket) in suggestedBuckets.OrderByDescending(kv => kv.Value.Faces.Count))
        {
            var avgSim = bucket.SimCount > 0 ? (float)(bucket.SimSum / bucket.SimCount) : 0.70f;
            var samples = PickDiverseSampleFaces(bucket.Faces, maxSamples: 20);
            result.Add(new FaceClusterSummary
            {
                ClusterId = clusterId++,
                Faces = bucket.Faces,
                RepresentativeFace = samples[0],
                SampleFaces = samples,
                SuggestedPersonName = personName,
                SuggestedConfidence = avgSim
            });
        }

        foreach (var members in trulyUnknownClusters.OrderByDescending(m => m.Count))
        {
            var samples = PickDiverseSampleFaces(members, maxSamples: 20);
            result.Add(new FaceClusterSummary
            {
                ClusterId = clusterId++,
                Faces = members,
                RepresentativeFace = samples[0],
                SampleFaces = samples,
                SuggestedPersonName = null,
                SuggestedConfidence = 0f
            });
        }

        return result
            .OrderByDescending(c => !string.IsNullOrWhiteSpace(c.SuggestedPersonName))
            .ThenByDescending(c => c.Count)
            .ToList();
    }

    public static IReadOnlyList<FaceRegionItem> PickDiverseSampleFaces(IReadOnlyList<FaceRegionItem> members, int maxSamples = 5)
    {
        if (members.Count <= maxSamples) return members.OrderByDescending(m => m.Confidence).ToList();

        var sorted = members.OrderByDescending(m => m.Confidence).ToList();
        var picked = new List<FaceRegionItem>(maxSamples) { sorted[0] };
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sorted[0].MediaFilePath };

        // Spread evenly across the sorted list so the user sees varied angles/lighting, preferring distinct photos
        var step = Math.Max(1, sorted.Count / maxSamples);
        for (var i = step; i < sorted.Count && picked.Count < maxSamples; i += step)
        {
            if (seenPaths.Add(sorted[i].MediaFilePath))
            {
                picked.Add(sorted[i]);
            }
        }

        for (var i = 1; i < sorted.Count && picked.Count < maxSamples; i++)
        {
            if (!picked.Contains(sorted[i]))
            {
                picked.Add(sorted[i]);
            }
        }

        return picked;
    }

    public async Task<byte[]?> CropFaceThumbnailJpegAsync(
        string filePath,
        float rx,
        float ry,
        float rw,
        float rh,
        int sizePx = 112,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        try
        {
            // Use WIC/Skia decoder so HEIC, AVIF, and RAW face avatars render just as crisply as JPEGs!
            var bgra = await _decoder.DecodeBgraAsync(filePath, MediaType.Photo, maxEdgePx: 800, ct).ConfigureAwait(false);
            if (bgra is null || bgra.Width <= 0 || bgra.Height <= 0) return null;

            using var src = new SKBitmap(new SKImageInfo(bgra.Width, bgra.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            Marshal.Copy(bgra.BgraPixels, 0, src.GetPixels(), bgra.BgraPixels.Length);

            var cx = (rx + rw * 0.5f) * src.Width;
            var cy = (ry + rh * 0.5f) * src.Height;
            var side = Math.Max(rw * src.Width, rh * src.Height) * 1.45f;
            side = Math.Clamp(side, 24f, Math.Min(src.Width, src.Height));

            var left = Math.Clamp(cx - side * 0.5f, 0f, src.Width - side);
            var top = Math.Clamp(cy - side * 0.5f, 0f, src.Height - side);

            using var dst = new SKBitmap(sizePx, sizePx, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(dst))
            {
                canvas.Clear(SKColors.Black);
                var srcRect = new SKRect(left, top, left + side, top + side);
                var dstRect = new SKRect(0, 0, sizePx, sizePx);
                using var paint = new SKPaint { IsAntialias = true };
                canvas.DrawBitmap(src, srcRect, dstRect, paint);
            }

            using var img = SKImage.FromBitmap(dst);
            using var data = img.Encode(SKEncodedImageFormat.Jpeg, 86);
            return data?.ToArray();
        }
        catch
        {
            return null;
        }
    }
}
