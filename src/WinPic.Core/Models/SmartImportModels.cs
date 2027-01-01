namespace WinPic.Core.Models;

public enum SuggestionSource : byte
{
    LibraryHistory = 0,
    Geolocation = 1,
    Calendar = 2,
    FaceRecognition = 3,
    OnnxVision = 4,
    LocalVlm = 5
}

public sealed record SuggestionChip(
    string Text,
    SuggestionSource Source,
    float Confidence,
    string? Reason = null)
{
    public string BadgePrefix => Source switch
    {
        SuggestionSource.Calendar => "📅",
        SuggestionSource.Geolocation => "📍",
        SuggestionSource.LibraryHistory => "📚",
        SuggestionSource.FaceRecognition => "👤",
        SuggestionSource.OnnxVision => "👁",
        SuggestionSource.LocalVlm => "✨",
        _ => "•"
    };

    public string DisplayLabel => $"{BadgePrefix} {Text}";
}

public sealed record ImportGroupSuggestions(
    IReadOnlyList<SuggestionChip> NameSuggestions,
    IReadOnlyList<SuggestionChip> TagSuggestions,
    string? SummaryNote = null);

public sealed record CalendarEventItem(
    string EventUid,
    string CalendarName,
    string Summary,
    string Location,
    long StartUtcTicks,
    long EndUtcTicks,
    bool IsAllDay);

public sealed record PersonEraCentroid(
    int EraBucket, // Year / 5 (e.g. 2000..2004 -> 400, 2025..2029 -> 405)
    float[] CentroidEmbedding,
    int FaceCount);

public sealed record PersonEmbeddingRecord(
    int PersonId,
    string DisplayName,
    float[] CentroidEmbedding,
    long? BirthUtcTicks = null,
    IReadOnlyList<PersonEraCentroid>? EraCentroids = null);

public sealed record NearbyMediaSummary(
    string FolderName,
    string LocationName,
    IReadOnlyList<string> Tags,
    int MediaCount);

public sealed record GeoPlaceMatch(
    string City,
    string Region,
    string Country,
    double DistanceKm)
{
    public string ShortLabel => string.IsNullOrEmpty(Region) ? $"{City}, {Country}" : $"{City}, {Region}";
}
