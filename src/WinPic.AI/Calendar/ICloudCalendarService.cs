using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.AI.Calendar;

/// <summary>
/// Connects to iCloud Calendar via standard CalDAV (with DPAPI-encrypted App-Specific Password)
/// AND/OR imports .ics files and subscribed webcal:// / https:// .ics URLs into the local SQLite CalendarEvents cache.
/// </summary>
public sealed class ICloudCalendarService : IDisposable
{
    private static readonly XNamespace NsDav = "DAV:";
    private static readonly XNamespace NsCalDav = "urn:ietf:params:xml:ns:caldav";

    private readonly ICatalogRepository _catalog;
    private readonly string _secretFilePath;
    private readonly HttpClient _http;

    public ICloudCalendarService(ICatalogRepository catalog, string appDataDirectory)
    {
        _catalog = catalog;
        Directory.CreateDirectory(appDataDirectory);
        _secretFilePath = Path.Combine(appDataDirectory, "icloud_cal.dpapi");

        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WinPic/1.0");
    }

    public bool HasSavedICloudPassword() => File.Exists(_secretFilePath);

    public void SaveICloudPasswordEncrypted(string appSpecificPassword)
    {
        if (string.IsNullOrWhiteSpace(appSpecificPassword))
        {
            if (File.Exists(_secretFilePath)) File.Delete(_secretFilePath);
            return;
        }

        var plainBytes = Encoding.UTF8.GetBytes(appSpecificPassword.Trim());
        var encrypted = ProtectedData.Protect(plainBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_secretFilePath, encrypted);
    }

    public string? TryLoadICloudPassword()
    {
        try
        {
            if (!File.Exists(_secretFilePath)) return null;
            var encrypted = File.ReadAllBytes(_secretFilePath);
            var plain = ProtectedData.Unprotect(encrypted, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    public async Task<(int ImportedEvents, string Message)> SyncFromIcsSourceAsync(string urlOrFilePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(urlOrFilePath))
        {
            return (0, "No .ics file or URL specified.");
        }

        var trimmed = urlOrFilePath.Trim();
        string icsText;
        string calName;

        if (File.Exists(trimmed))
        {
            icsText = await File.ReadAllTextAsync(trimmed, ct).ConfigureAwait(false);
            calName = Path.GetFileNameWithoutExtension(trimmed);
        }
        else
        {
            if (trimmed.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = "https://" + trimmed["webcal://".Length..];
            }

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            {
                return (0, "Invalid .ics path or URL.");
            }

            icsText = await _http.GetStringAsync(uri, ct).ConfigureAwait(false);
            calName = uri.Host;
        }

        var events = IcsCalendarParser.Parse(icsText, calName);
        await _catalog.UpsertCalendarEventsAsync(events, ct).ConfigureAwait(false);
        return (events.Count, $"Cached {events.Count:N0} calendar events from {calName}.");
    }

    public async Task<(int ImportedEvents, string Message)> SyncFromICloudCalDavAsync(
        string appleId,
        string appSpecificPassword,
        string serverUrl = "https://caldav.icloud.com",
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(appleId) || string.IsNullOrWhiteSpace(appSpecificPassword))
        {
            return (0, "Apple ID and App-Specific Password are required for iCloud CalDAV.");
        }

        var startRange = fromUtc ?? DateTimeOffset.UtcNow.AddYears(-2);
        var endRange = toUtc ?? DateTimeOffset.UtcNow.AddMonths(3);
        var baseUri = new Uri(serverUrl.TrimEnd('/') + "/");
        var authHeader = CreateBasicAuthHeader(appleId.Trim(), appSpecificPassword.Trim());

        // Step 1: Discover current-user-principal
        var principalXml = await SendDavRequestAsync(
            new HttpMethod("PROPFIND"),
            baseUri,
            authHeader,
            depth: "0",
            body: """
                  <?xml version="1.0" encoding="utf-8" ?>
                  <d:propfind xmlns:d="DAV:">
                    <d:prop><d:current-user-principal /></d:prop>
                  </d:propfind>
                  """,
            ct).ConfigureAwait(false);

        var principalHref = principalXml.Descendants(NsDav + "current-user-principal")
            .Descendants(NsDav + "href").FirstOrDefault()?.Value;
        if (string.IsNullOrWhiteSpace(principalHref))
        {
            return (0, "iCloud CalDAV authentication succeeded, but principal URL was not returned.");
        }

        var principalUri = new Uri(baseUri, principalHref);

        // Step 2: Discover calendar-home-set
        var homeXml = await SendDavRequestAsync(
            new HttpMethod("PROPFIND"),
            principalUri,
            authHeader,
            depth: "0",
            body: """
                  <?xml version="1.0" encoding="utf-8" ?>
                  <d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                    <d:prop><c:calendar-home-set /></d:prop>
                  </d:propfind>
                  """,
            ct).ConfigureAwait(false);

        var homeHref = homeXml.Descendants(NsCalDav + "calendar-home-set")
            .Descendants(NsDav + "href").FirstOrDefault()?.Value;
        if (string.IsNullOrWhiteSpace(homeHref))
        {
            return (0, "Could not locate iCloud calendar-home-set.");
        }

        var homeUri = new Uri(principalUri, homeHref);

        // Step 3: Enumerate individual calendars under calendar-home-set
        var calListXml = await SendDavRequestAsync(
            new HttpMethod("PROPFIND"),
            homeUri,
            authHeader,
            depth: "1",
            body: """
                  <?xml version="1.0" encoding="utf-8" ?>
                  <d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                    <d:prop>
                      <d:displayname />
                      <d:resourcetype />
                    </d:prop>
                  </d:propfind>
                  """,
            ct).ConfigureAwait(false);

        var calendars = new List<(Uri CalendarUri, string Name)>();
        foreach (var response in calListXml.Descendants(NsDav + "response"))
        {
            var isCalendar = response.Descendants(NsCalDav + "calendar").Any();
            if (!isCalendar) continue;

            var href = response.Element(NsDav + "href")?.Value;
            var displayName = response.Descendants(NsDav + "displayname").FirstOrDefault()?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(href))
            {
                calendars.Add((new Uri(homeUri, href), string.IsNullOrWhiteSpace(displayName) ? "iCloud" : displayName));
            }
        }

        // Step 4: REPORT calendar-query over time-range for each calendar
        var allEvents = new List<CalendarEventItem>();
        var rangeStartStr = startRange.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'");
        var rangeEndStr = endRange.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'");

        var reportBody = $"""
            <?xml version="1.0" encoding="utf-8" ?>
            <c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:prop>
                <d:getetag />
                <c:calendar-data />
              </d:prop>
              <c:filter>
                <c:comp-filter name="VCALENDAR">
                  <c:comp-filter name="VEVENT">
                    <c:time-range start="{rangeStartStr}" end="{rangeEndStr}" />
                  </c:comp-filter>
                </c:comp-filter>
              </c:filter>
            </c:calendar-query>
            """;

        foreach (var (calUri, calName) in calendars)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var reportXml = await SendDavRequestAsync(
                    new HttpMethod("REPORT"),
                    calUri,
                    authHeader,
                    depth: "1",
                    body: reportBody,
                    ct).ConfigureAwait(false);

                foreach (var calData in reportXml.Descendants(NsCalDav + "calendar-data"))
                {
                    if (!string.IsNullOrWhiteSpace(calData.Value))
                    {
                        allEvents.AddRange(IcsCalendarParser.Parse(calData.Value, calName));
                    }
                }
            }
            catch
            {
                // Skip inaccessible/subscribed calendars cleanly
            }
        }

        await _catalog.UpsertCalendarEventsAsync(allEvents, ct).ConfigureAwait(false);
        return (allEvents.Count, $"Synced {allEvents.Count:N0} events across {calendars.Count} iCloud calendar(s).");
    }

    private async Task<XDocument> SendDavRequestAsync(
        HttpMethod method,
        Uri uri,
        AuthenticationHeaderValue auth,
        string depth,
        string body,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, uri);
        req.Headers.Authorization = auth;
        req.Headers.Add("Depth", depth);
        req.Content = new StringContent(body, Encoding.UTF8, "application/xml");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var content = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"CalDAV HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}). Check your Apple ID and App-Specific Password.");
        }

        return XDocument.Parse(content);
    }

    private static AuthenticationHeaderValue CreateBasicAuthHeader(string username, string password)
    {
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        return new AuthenticationHeaderValue("Basic", token);
    }

    public void Dispose() => _http.Dispose();
}
