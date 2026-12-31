using System.Text;
using System.Text.Json;
using WinPic.Core.Models;

namespace WinPic.AI.Ollama;

/// <summary>
/// Optional local Ollama Vision-Language Model client (e.g., gemma3:4b, qwen2.5vl:3b, llava).
/// Runs strictly against localhost to fuse sample photo thumbnails + calendar + location + people
/// into natural human-style group titles and tags.
/// </summary>
public sealed class OllamaVisionClient : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(45) };

    public async Task<(bool Connected, IReadOnlyList<string> Models, string Message)> TestConnectionAndListModelsAsync(
        string endpoint,
        CancellationToken ct = default)
    {
        try
        {
            var baseUri = endpoint.TrimEnd('/');
            var json = await _http.GetStringAsync($"{baseUri}/api/tags", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            var models = new List<string>();
            if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.TryGetProperty("name", out var nameProp) && nameProp.GetString() is { Length: > 0 } name)
                    {
                        models.Add(name);
                    }
                }
            }

            return (true, models, models.Count > 0
                ? $"Connected to Ollama ({models.Count} local model(s) installed)."
                : "Connected to Ollama, but no models are pulled yet (e.g. run 'ollama pull gemma3:4b').");
        }
        catch (Exception ex)
        {
            return (false, [], $"Ollama not reachable at {endpoint}: {ex.Message}");
        }
    }

    public async Task<(List<SuggestionChip> Names, List<SuggestionChip> Tags)> GenerateSuggestionsAsync(
        string endpoint,
        string model,
        IReadOnlyList<byte[]> sampleThumbnails,
        string groupContextSummary,
        IReadOnlyList<string> existingUserTags,
        CancellationToken ct = default)
    {
        var names = new List<SuggestionChip>();
        var tags = new List<SuggestionChip>();

        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model)) return (names, tags);

        try
        {
            var baseUri = endpoint.TrimEnd('/');
            var existingTagsSample = existingUserTags.Count > 0
                ? string.Join(", ", existingUserTags.Take(50))
                : "(none yet)";

            var prompt = $$"""
                You are a photo library assistant helping name an imported group of photos/videos and choose concise tags.
                Context for this photo group:
                {{groupContextSummary}}

                Existing tags in the user's library (prefer matching these exact tag names/hierarchies when relevant):
                {{existingTagsSample}}

                Look at the attached sample thumbnails and context, then respond ONLY with valid JSON matching this schema:
                {
                  "groupNames": ["Short descriptive folder title 1", "Short title 2"],
                  "tags": ["Tag1", "Tag2", "Tag3"]
                }
                Keep groupNames concise (2-5 words, no dates since dates are added automatically). Provide 1-2 groupNames and 2-5 tags.
                """;

            var base64Images = sampleThumbnails.Take(3).Select(Convert.ToBase64String).ToArray();
            var payload = new
            {
                model = model.Trim(),
                prompt,
                images = base64Images,
                stream = false,
                format = "json"
            };

            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync($"{baseUri}/api/generate", content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (names, tags);

            var respJson = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var outer = JsonDocument.Parse(respJson);
            if (!outer.RootElement.TryGetProperty("response", out var innerTextEl)) return (names, tags);

            var innerText = innerTextEl.GetString();
            if (string.IsNullOrWhiteSpace(innerText)) return (names, tags);

            using var inner = JsonDocument.Parse(innerText);
            if (inner.RootElement.TryGetProperty("groupNames", out var namesArr) && namesArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var n in namesArr.EnumerateArray())
                {
                    var txt = n.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(txt))
                    {
                        names.Add(new SuggestionChip(txt, SuggestionSource.LocalVlm, 0.88f, $"Suggested by {model}"));
                    }
                }
            }

            if (inner.RootElement.TryGetProperty("tags", out var tagsArr) && tagsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tagsArr.EnumerateArray())
                {
                    var txt = t.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(txt))
                    {
                        tags.Add(new SuggestionChip(txt, SuggestionSource.LocalVlm, 0.82f, $"Suggested by {model}"));
                    }
                }
            }
        }
        catch
        {
            // Non-blocking optional VLM enrichment
        }

        return (names, tags);
    }

    public void Dispose() => _http.Dispose();
}
