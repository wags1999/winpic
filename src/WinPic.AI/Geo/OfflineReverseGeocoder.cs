using System.Globalization;
using WinPic.Core.Models;

namespace WinPic.AI.Geo;

/// <summary>
/// 100% offline reverse geocoder mapping GPS (Latitude, Longitude) to the nearest city/landmark.
/// Includes a built-in major US/World cities &amp; national parks gazetteer and automatically loads an optional
/// GeoNames cities5000.txt placed in %LocalAppData%\WinPic\Models\cities.txt for full global precision.
/// </summary>
public sealed class OfflineReverseGeocoder
{
    private readonly record struct PlaceEntry(string City, string Region, string Country, double Lat, double Lon);

    private readonly List<PlaceEntry> _places;

    public OfflineReverseGeocoder(string? modelsDirectory = null)
    {
        _places = BuildBuiltInPlaces();

        if (!string.IsNullOrWhiteSpace(modelsDirectory))
        {
            var customFile = Path.Combine(modelsDirectory, "cities.txt");
            if (File.Exists(customFile))
            {
                TryLoadGeoNamesTsv(customFile);
            }
        }
    }

    public GeoPlaceMatch? FindNearestPlace(double latitude, double longitude, double maxRadiusKm = 110.0)
    {
        PlaceEntry? best = null;
        var bestDist = double.MaxValue;

        foreach (var p in _places)
        {
            // Fast bounding-box reject before Haversine trig (~160 km lat / ~200 km lon window)
            if (Math.Abs(p.Lat - latitude) > 1.6 || Math.Abs(p.Lon - longitude) > 2.4)
            {
                continue;
            }

            var dist = HaversineKm(latitude, longitude, p.Lat, p.Lon);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = p;
            }
        }

        if (best is null || bestDist > maxRadiusKm) return null;
        return new GeoPlaceMatch(best.Value.City, best.Value.Region, best.Value.Country, Math.Round(bestDist, 1));
    }

    private void TryLoadGeoNamesTsv(string filePath)
    {
        try
        {
            foreach (var line in File.ReadLines(filePath))
            {
                var cols = line.Split('\t');
                // Standard GeoNames cities5000.txt format: [1]=name, [4]=lat, [5]=lon, [8]=country, [10]=admin1
                if (cols.Length >= 11 &&
                    double.TryParse(cols[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) &&
                    double.TryParse(cols[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon))
                {
                    _places.Add(new PlaceEntry(cols[1], cols[10], cols[8], lat, lon));
                }
            }
        }
        catch
        {
            // Ignore malformed custom cities file
        }
    }

    private static double HaversineKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371.0;
        var dLat = (lat2 - lat1) * Math.PI / 180.0;
        var dLon = (lon2 - lon1) * Math.PI / 180.0;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    private static List<PlaceEntry> BuildBuiltInPlaces() =>
    [
        // Major US Metro Areas & Vacation Destinations
        new("New York", "NY", "USA", 40.7128, -74.0060),
        new("Los Angeles", "CA", "USA", 34.0522, -118.2437),
        new("Chicago", "IL", "USA", 41.8781, -87.6298),
        new("Houston", "TX", "USA", 29.7604, -95.3698),
        new("Phoenix", "AZ", "USA", 33.4484, -112.0740),
        new("Philadelphia", "PA", "USA", 39.9526, -75.1652),
        new("San Antonio", "TX", "USA", 29.4241, -98.4936),
        new("San Diego", "CA", "USA", 32.7157, -117.1611),
        new("Dallas", "TX", "USA", 32.7767, -96.7970),
        new("Austin", "TX", "USA", 30.2672, -97.7431),
        new("San Francisco", "CA", "USA", 37.7749, -122.4194),
        new("Seattle", "WA", "USA", 47.6062, -122.3321),
        new("Denver", "CO", "USA", 39.7392, -104.9903),
        new("Boston", "MA", "USA", 42.3601, -71.0589),
        new("Washington", "DC", "USA", 38.9072, -77.0369),
        new("Miami", "FL", "USA", 25.7617, -80.1918),
        new("Orlando", "FL", "USA", 28.5383, -81.3792),
        new("Tampa", "FL", "USA", 27.9506, -82.4572),
        new("Atlanta", "GA", "USA", 33.7490, -84.3880),
        new("Nashville", "TN", "USA", 36.1627, -86.7816),
        new("New Orleans", "LA", "USA", 29.9511, -90.0715),
        new("Las Vegas", "NV", "USA", 36.1699, -115.1398),
        new("Portland", "OR", "USA", 45.5152, -122.6784),
        new("Minneapolis", "MN", "USA", 44.9778, -93.2650),
        new("Salt Lake City", "UT", "USA", 40.7608, -111.8910),
        new("Kansas City", "MO", "USA", 39.0997, -94.5786),
        new("St. Louis", "MO", "USA", 38.6270, -90.1994),
        new("Indianapolis", "IN", "USA", 39.7684, -86.1581),
        new("Columbus", "OH", "USA", 39.9612, -82.9988),
        new("Detroit", "MI", "USA", 42.3314, -83.0458),
        new("Charlotte", "NC", "USA", 35.2271, -80.8431),
        new("Raleigh", "NC", "USA", 35.7796, -78.6382),
        new("San Jose", "CA", "USA", 37.3382, -121.8863),
        new("Sacramento", "CA", "USA", 38.5816, -121.4944),
        new("Fresno", "CA", "USA", 36.7378, -119.7871),
        new("Santa Barbara", "CA", "USA", 34.4208, -119.6982),
        new("Monterey", "CA", "USA", 36.6002, -121.8947),
        new("Napa", "CA", "USA", 38.2975, -122.2869),
        new("Palm Springs", "CA", "USA", 33.8303, -116.5453),
        new("Anaheim", "CA", "USA", 33.8366, -117.9143),
        new("Lake Tahoe", "CA", "USA", 39.0968, -120.0324),
        new("Pittsburgh", "PA", "USA", 40.4406, -79.9959),
        new("Cleveland", "OH", "USA", 41.4993, -81.6944),
        new("Cincinnati", "OH", "USA", 39.1031, -84.5120),
        new("Milwaukee", "WI", "USA", 43.0389, -87.9065),
        new("Madison", "WI", "USA", 43.0731, -89.4012),
        new("Green Bay", "WI", "USA", 44.5133, -88.0133),
        new("Des Moines", "IA", "USA", 41.5868, -93.6250),
        new("Iowa City", "IA", "USA", 41.6611, -91.5302),
        new("Cedar Rapids", "IA", "USA", 41.9779, -91.6656),
        new("Omaha", "NE", "USA", 41.2565, -95.9345),
        new("Lincoln", "NE", "USA", 40.8136, -96.7026),
        new("Sioux Falls", "SD", "USA", 43.5446, -96.7311),
        new("Rapid City", "SD", "USA", 44.0805, -103.2310),
        new("Fargo", "ND", "USA", 46.8772, -96.7898),
        new("Duluth", "MN", "USA", 46.7867, -92.1005),
        new("Rochester", "MN", "USA", 44.0121, -92.4802),
        new("Wichita", "KS", "USA", 37.6872, -97.3301),
        new("Oklahoma City", "OK", "USA", 35.4676, -97.5164),
        new("Tulsa", "OK", "USA", 36.1540, -95.9928),
        new("Little Rock", "AR", "USA", 34.7465, -92.2896),
        new("Bentonville", "AR", "USA", 36.3729, -94.2088),
        new("Memphis", "TN", "USA", 35.1495, -90.0490),
        new("Knoxville", "TN", "USA", 35.9606, -83.9207),
        new("Chattanooga", "TN", "USA", 35.0456, -85.3097),
        new("Louisville", "KY", "USA", 38.2527, -85.7585),
        new("Lexington", "KY", "USA", 38.0406, -84.5037),
        new("Birmingham", "AL", "USA", 33.5186, -86.8104),
        new("Huntsville", "AL", "USA", 34.7304, -86.5861),
        new("Jackson", "MS", "USA", 32.2988, -90.1848),
        new("Baton Rouge", "LA", "USA", 30.4515, -91.1871),
        new("Jacksonville", "FL", "USA", 30.3322, -81.6557),
        new("Fort Lauderdale", "FL", "USA", 26.1224, -80.1373),
        new("Naples", "FL", "USA", 26.1420, -81.7948),
        new("Key West", "FL", "USA", 24.5551, -81.7800),
        new("Pensacola", "FL", "USA", 30.4213, -87.2169),
        new("Destin", "FL", "USA", 30.3935, -86.4958),
        new("Savannah", "GA", "USA", 32.0809, -81.0912),
        new("Charleston", "SC", "USA", 32.7765, -79.9311),
        new("Myrtle Beach", "SC", "USA", 33.6891, -78.8867),
        new("Greenville", "SC", "USA", 34.8526, -82.3940),
        new("Asheville", "NC", "USA", 35.5951, -82.5515),
        new("Wilmington", "NC", "USA", 34.2104, -77.8868),
        new("Richmond", "VA", "USA", 37.5407, -77.4360),
        new("Virginia Beach", "VA", "USA", 36.8529, -75.9780),
        new("Charlottesville", "VA", "USA", 38.0293, -78.4767),
        new("Baltimore", "MD", "USA", 39.2904, -76.6122),
        new("Annapolis", "MD", "USA", 38.9784, -76.4922),
        new("Newark", "NJ", "USA", 40.7357, -74.1724),
        new("Atlantic City", "NJ", "USA", 39.3643, -74.4229),
        new("Hartford", "CT", "USA", 41.7658, -72.6734),
        new("New Haven", "CT", "USA", 41.3083, -72.9279),
        new("Providence", "RI", "USA", 41.8240, -71.4128),
        new("Newport", "RI", "USA", 41.4901, -71.3128),
        new("Portland", "ME", "USA", 43.6591, -70.2568),
        new("Bar Harbor", "ME", "USA", 44.3876, -68.2039),
        new("Burlington", "VT", "USA", 44.4759, -73.2121),
        new("Manchester", "NH", "USA", 42.9956, -71.4548),
        new("Albany", "NY", "USA", 42.6526, -73.7562),
        new("Syracuse", "NY", "USA", 43.0481, -76.1474),
        new("Rochester", "NY", "USA", 43.1566, -77.6088),
        new("Buffalo", "NY", "USA", 42.8864, -78.8784),
        new("Niagara Falls", "NY", "USA", 43.0962, -79.0377),
        new("Grand Rapids", "MI", "USA", 42.9634, -85.6681),
        new("Ann Arbor", "MI", "USA", 42.2808, -83.7430),
        new("Traverse City", "MI", "USA", 44.7631, -85.6206),
        new("Fort Wayne", "IN", "USA", 41.0793, -85.1394),
        new("South Bend", "IN", "USA", 41.6764, -86.2520),
        new("Peoria", "IL", "USA", 40.6936, -89.5890),
        new("Champaign", "IL", "USA", 40.1164, -88.2434),
        new("Springfield", "IL", "USA", 39.7817, -89.6501),
        new("Springfield", "MO", "USA", 37.2090, -93.2923),
        new("Branson", "MO", "USA", 36.6437, -93.2185),
        new("Colorado Springs", "CO", "USA", 38.8339, -104.8214),
        new("Boulder", "CO", "USA", 40.0150, -105.2705),
        new("Fort Collins", "CO", "USA", 40.5853, -105.0844),
        new("Aspen", "CO", "USA", 39.1911, -106.8175),
        new("Vail", "CO", "USA", 39.6403, -106.3742),
        new("Albuquerque", "NM", "USA", 35.0844, -106.6504),
        new("Santa Fe", "NM", "USA", 35.6870, -105.9378),
        new("Tucson", "AZ", "USA", 32.2226, -110.9747),
        new("Sedona", "AZ", "USA", 34.8697, -111.7610),
        new("Flagstaff", "AZ", "USA", 35.1983, -111.6513),
        new("El Paso", "TX", "USA", 31.7619, -106.4850),
        new("Fort Worth", "TX", "USA", 32.7555, -97.3308),
        new("Galveston", "TX", "USA", 29.3013, -94.7977),
        new("Corpus Christi", "TX", "USA", 27.8006, -97.3964),
        new("Reno", "NV", "USA", 39.5296, -119.8138),
        new("Boise", "ID", "USA", 43.6150, -116.2023),
        new("Spokane", "WA", "USA", 47.6588, -117.4260),
        new("Tacoma", "WA", "USA", 47.2529, -122.4443),
        new("Eugene", "OR", "USA", 44.0521, -123.0868),
        new("Bend", "OR", "USA", 44.0582, -121.3153),
        new("Bozeman", "MT", "USA", 45.6770, -111.0429),
        new("Missoula", "MT", "USA", 46.8721, -113.9940),
        new("Glacier National Park", "MT", "USA", 48.7596, -113.7870),
        new("Jackson Hole", "WY", "USA", 43.4799, -110.7624),
        new("Moab", "UT", "USA", 38.5733, -109.5498),
        new("Park City", "UT", "USA", 40.6461, -111.4980),
        new("Honolulu", "HI", "USA", 21.3069, -157.8583),
        new("Maui", "HI", "USA", 20.7984, -156.3319),
        new("Kauai", "HI", "USA", 22.0964, -159.5261),
        new("Kona", "HI", "USA", 19.6400, -155.9969),
        new("Anchorage", "AK", "USA", 61.2181, -149.9003),
        new("Juneau", "AK", "USA", 58.3019, -134.4197),
        new("Fairbanks", "AK", "USA", 64.8378, -147.7164),
        new("San Juan", "PR", "USA", 18.4655, -66.1057),
        new("Yosemite National Park", "CA", "USA", 37.8651, -119.5383),
        new("Grand Canyon", "AZ", "USA", 36.1069, -112.1129),
        new("Yellowstone", "WY", "USA", 44.4280, -110.5885),
        new("Zion National Park", "UT", "USA", 37.2982, -113.0263),
        new("Rocky Mountain National Park", "CO", "USA", 40.3428, -105.6836),
        new("Great Smoky Mountains", "TN", "USA", 35.6118, -83.4895),
        new("Acadia National Park", "ME", "USA", 44.3386, -68.2733),
        // Major International Destinations
        new("London", "England", "UK", 51.5074, -0.1278),
        new("Edinburgh", "Scotland", "UK", 55.9533, -3.1883),
        new("Dublin", "Leinster", "Ireland", 53.3498, -6.2603),
        new("Paris", "Île-de-France", "France", 48.8566, 2.3522),
        new("Nice", "Provence", "France", 43.7102, 7.2620),
        new("Rome", "Lazio", "Italy", 41.9028, 12.4964),
        new("Venice", "Veneto", "Italy", 45.4408, 12.3155),
        new("Florence", "Tuscany", "Italy", 43.7696, 11.2558),
        new("Milan", "Lombardy", "Italy", 45.4642, 9.1900),
        new("Naples", "Campania", "Italy", 40.8518, 14.2681),
        new("Barcelona", "Catalonia", "Spain", 41.3851, 2.1734),
        new("Madrid", "Madrid", "Spain", 40.4168, -3.7038),
        new("Lisbon", "Lisbon", "Portugal", 38.7223, -9.1393),
        new("Amsterdam", "North Holland", "Netherlands", 52.3676, 4.9041),
        new("Brussels", "Brussels", "Belgium", 50.8503, 4.3517),
        new("Berlin", "Berlin", "Germany", 52.5200, 13.4050),
        new("Munich", "Bavaria", "Germany", 48.1351, 11.5820),
        new("Frankfurt", "Hesse", "Germany", 50.1109, 8.6821),
        new("Vienna", "Vienna", "Austria", 48.2082, 16.3738),
        new("Prague", "Bohemia", "Czechia", 50.0755, 14.4378),
        new("Zurich", "Zurich", "Switzerland", 47.3769, 8.5417),
        new("Geneva", "Geneva", "Switzerland", 46.2044, 6.1432),
        new("Athens", "Attica", "Greece", 37.9838, 23.7275),
        new("Santorini", "Cyclades", "Greece", 36.3932, 25.4615),
        new("Stockholm", "Stockholm", "Sweden", 59.3293, 18.0686),
        new("Copenhagen", "Capital", "Denmark", 55.6761, 12.5683),
        new("Reykjavik", "Capital", "Iceland", 64.1466, -21.9426),
        new("Tokyo", "Tokyo", "Japan", 35.6762, 139.6503),
        new("Kyoto", "Kyoto", "Japan", 35.0116, 135.7681),
        new("Osaka", "Osaka", "Japan", 34.6937, 135.5023),
        new("Seoul", "Seoul", "South Korea", 37.5665, 126.9780),
        new("Singapore", "", "Singapore", 1.3521, 103.8198),
        new("Bangkok", "", "Thailand", 13.7563, 100.5018),
        new("Sydney", "NSW", "Australia", -33.8688, 151.2093),
        new("Melbourne", "VIC", "Australia", -37.8136, 144.9631),
        new("Auckland", "", "New Zealand", -36.8485, 174.7633),
        new("Toronto", "ON", "Canada", 43.6532, -79.3832),
        new("Montreal", "QC", "Canada", 45.5017, -73.5673),
        new("Vancouver", "BC", "Canada", 49.2827, -123.1207),
        new("Calgary", "AB", "Canada", 51.0447, -114.0719),
        new("Banff", "AB", "Canada", 51.1784, -115.5708),
        new("Cancun", "Quintana Roo", "Mexico", 21.1619, -86.8515),
        new("Cabo San Lucas", "BCS", "Mexico", 22.8905, -109.9167),
        new("Puerto Vallarta", "Jalisco", "Mexico", 20.6534, -105.2253),
        new("Mexico City", "CDMX", "Mexico", 19.4326, -99.1332),
        new("Nassau", "", "Bahamas", 25.0443, -77.3504),
        new("Punta Cana", "", "Dominican Republic", 18.5601, -68.3725)
    ];
}
