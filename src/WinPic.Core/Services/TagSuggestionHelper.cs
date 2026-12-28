using WinPic.Core.Models;

namespace WinPic.Core.Services;

/// <summary>
/// Provides ranked autocomplete suggestions from existing library tags for both single-tag
/// and comma-separated multi-tag inputs (Gallery Inspector and Import Window).
/// </summary>
public static class TagSuggestionHelper
{
    public static IReadOnlyList<string> GetSuggestions(
        string currentInput,
        IReadOnlyList<TagNode> allTags,
        IEnumerable<string>? alreadyAppliedTags = null,
        bool commaSeparated = false,
        int maxResults = 10)
    {
        if (allTags.Count == 0) return [];

        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (alreadyAppliedTags is not null)
        {
            foreach (var t in alreadyAppliedTags)
            {
                if (!string.IsNullOrWhiteSpace(t)) excluded.Add(t.Trim());
            }
        }

        string activeToken;
        if (commaSeparated)
        {
            var lastSep = currentInput.LastIndexOfAny([',', ';']);
            if (lastSep >= 0)
            {
                var priorPart = currentInput[..lastSep];
                foreach (var p in priorPart.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    excluded.Add(p);
                }
                activeToken = currentInput[(lastSep + 1)..].Trim();
            }
            else
            {
                activeToken = currentInput.Trim();
            }
        }
        else
        {
            activeToken = currentInput.Trim();
        }

        if (activeToken.Length == 0)
        {
            return [];
        }

        var scored = new List<(string FullPath, int Rank, int Count)>();
        foreach (var node in allTags)
        {
            if (excluded.Contains(node.FullPath)) continue;

            int rank;
            if (node.Name.StartsWith(activeToken, StringComparison.OrdinalIgnoreCase))
            {
                rank = 0; // Leaf prefix match (highest priority)
            }
            else if (node.FullPath.StartsWith(activeToken, StringComparison.OrdinalIgnoreCase))
            {
                rank = 1; // Full-path prefix match
            }
            else if (node.FullPath.Contains(activeToken, StringComparison.OrdinalIgnoreCase))
            {
                rank = 2; // Substring match anywhere in hierarchy
            }
            else
            {
                continue;
            }

            scored.Add((node.FullPath, rank, node.ItemCount));
        }

        return scored
            .OrderBy(x => x.Rank)
            .ThenByDescending(x => x.Count)
            .ThenBy(x => x.FullPath, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .Select(x => x.FullPath)
            .ToArray();
    }

    public static string ApplyCommaSeparatedSuggestion(string currentInput, string chosenTag)
    {
        var lastSep = currentInput.LastIndexOfAny([',', ';']);
        if (lastSep < 0)
        {
            return $"{chosenTag}, ";
        }

        var prefix = currentInput[..(lastSep + 1)].TrimEnd();
        return $"{prefix} {chosenTag}, ";
    }
}
