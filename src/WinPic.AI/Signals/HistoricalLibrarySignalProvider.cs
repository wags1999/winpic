using System.Text.RegularExpressions;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.AI.Signals;

/// <summary>
/// Generates zero-model, high-precision name and tag suggestions by mining the user's own previous media library:
/// nearby GPS history, same-calendar-day recurring events from prior years, major holidays, and tag co-occurrence.
/// </summary>
public sealed partial class HistoricalLibrarySignalProvider
{
    [GeneratedRegex(@"^\d{4}[-_]\d{2}[-_]\d{2}\s*[-_]?\s*", RegexOptions.Compiled)]
    private static partial Regex LeadingDatePrefixRegex();

    private readonly ICatalogRepository _catalog;

    public HistoricalLibrarySignalProvider(ICatalogRepository catalog)
    {
        _catalog = catalog;
    }

    public async Task<(List<SuggestionChip> Names, List<SuggestionChip> Tags)> AnalyzeAsync(
        DateTimeOffset groupStartLocal,
        double? latitude,
        double? longitude,
        IReadOnlyList<string> seedTags,
        CancellationToken ct = default)
    {
        var names = new List<SuggestionChip>();
        var tags = new List<SuggestionChip>();

        // 1. Nearby previously tagged/named media (within 2 km)
        if (latitude.HasValue && longitude.HasValue)
        {
            var nearby = await _catalog.QueryNearbyTaggedMediaAsync(latitude.Value, longitude.Value, radiusKm: 2.0, ct).ConfigureAwait(false);
            foreach (var n in nearby.Take(3))
            {
                var cleanFolder = StripLeadingDate(n.FolderName);
                if (!string.IsNullOrWhiteSpace(cleanFolder) && !IsGenericFolderName(cleanFolder))
                {
                    names.Add(new SuggestionChip(cleanFolder, SuggestionSource.LibraryHistory, 0.86f, $"{n.MediaCount} prior photos nearby"));
                }

                if (!string.IsNullOrWhiteSpace(n.LocationName))
                {
                    names.Add(new SuggestionChip(n.LocationName, SuggestionSource.LibraryHistory, 0.82f, "Previous location name"));
                }

                foreach (var t in n.Tags.Take(5))
                {
                    tags.Add(new SuggestionChip(t, SuggestionSource.LibraryHistory, 0.84f, "Used on nearby photos"));
                }
            }
        }

        // 2. Recurring same Month/Day from prior years (birthdays, anniversaries, annual traditions)
        var sameDay = await _catalog.QueryHistoricalSameDayEventsAsync(groupStartLocal.Month, groupStartLocal.Day, groupStartLocal.Year, ct).ConfigureAwait(false);
        foreach (var (folderName, prevTags) in sameDay.Take(3))
        {
            var clean = StripLeadingDate(folderName);
            if (!string.IsNullOrWhiteSpace(clean) && !IsGenericFolderName(clean))
            {
                names.Add(new SuggestionChip(clean, SuggestionSource.LibraryHistory, 0.78f, "Same date in a prior year"));
            }
            foreach (var t in prevTags.Take(4))
            {
                tags.Add(new SuggestionChip(t, SuggestionSource.LibraryHistory, 0.75f, "Used on same date in prior year"));
            }
        }

        // 3. Holiday date recognition
        var holiday = TryDetectHoliday(groupStartLocal.Date);
        if (holiday is not null)
        {
            names.Add(new SuggestionChip(holiday.Value.Name, SuggestionSource.LibraryHistory, 0.72f, "Calendar holiday"));
            tags.Add(new SuggestionChip(holiday.Value.Tag, SuggestionSource.LibraryHistory, 0.70f, "Calendar holiday"));
        }

        // 4. Tag co-occurrence based on all seed + newly matched tags
        var allSeeds = seedTags
            .Concat(tags.Select(t => t.Text))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();

        if (allSeeds.Length > 0)
        {
            var coTags = await _catalog.QueryCoOccurringTagsAsync(allSeeds, limit: 5, ct).ConfigureAwait(false);
            foreach (var (tagName, count) in coTags)
            {
                tags.Add(new SuggestionChip(tagName, SuggestionSource.LibraryHistory, 0.65f, $"Co-occurs {count}× in your library"));
            }
        }

        return (names, tags);
    }

    private static string StripLeadingDate(string folderName)
        => LeadingDatePrefixRegex().Replace(folderName.Trim(), string.Empty).Trim();

    private static bool IsGenericFolderName(string name)
    {
        return name.Length < 2 ||
               name.Equals("Pictures", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("DCIM", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Camera Roll", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Imports", StringComparison.OrdinalIgnoreCase) ||
               name.All(c => char.IsDigit(c) || c == '-' || c == '_');
    }

    private static (string Name, string Tag)? TryDetectHoliday(DateTime date)
    {
        if (date.Month == 1 && date.Day == 1) return ("New Year's Day", "Holidays/New Years");
        if (date.Month == 2 && date.Day == 14) return ("Valentine's Day", "Holidays/Valentines");
        if (date.Month == 7 && date.Day == 4) return ("4th of July", "Holidays/4th of July");
        if (date.Month == 10 && date.Day == 31) return ("Halloween", "Holidays/Halloween");
        if (date.Month == 12 && date.Day == 24) return ("Christmas Eve", "Holidays/Christmas");
        if (date.Month == 12 && date.Day == 25) return ("Christmas", "Holidays/Christmas");
        if (date.Month == 12 && date.Day == 31) return ("New Year's Eve", "Holidays/New Years");

        // US Thanksgiving: 4th Thursday of November
        if (date.Month == 11 && date.DayOfWeek == DayOfWeek.Thursday && date.Day is >= 22 and <= 28)
        {
            return ("Thanksgiving", "Holidays/Thanksgiving");
        }

        return null;
    }
}
