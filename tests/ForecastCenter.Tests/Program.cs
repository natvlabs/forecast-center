using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using ForecastCenter.Models;
using ForecastCenter.Services;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Open-Meteo forecast parsing", OpenMeteoParsing),
    ("Open-Meteo nearby temperatures reuse known cities", OpenMeteoKnownCities),
    ("Open-Meteo nearby cities across the date line", OpenMeteoDateLineCities),
    ("NWS alert parsing and non-US filtering", NwsAlertParsing),
    ("NWS narrative point URL disk cache", NwsNarrativePointCache),
    ("NOAA tide station lookup cache avoids catalog reload", NoaaTideLookupCache),
    ("NOAA tide catalog survives another caller cancelling", NoaaTideCatalogSharedCancellation),
    ("NOAA tide fallback stations do not poison lookup cache", NoaaTideFallbackDoesNotPoisonLookup),
    ("HRRR radar disk cache serves fresh frames without network", HrrrDiskCache),
    ("HRRR radar recovers from structurally corrupt disk cache", HrrrCorruptDiskCacheRecovers),
    ("Weather cache fallback", CacheFallback),
    ("Settings migration and per-location tide overrides", SettingsMigration)
};

var failures = new List<string>();
foreach (var test in tests)
{
    try { await test.Run(); Console.WriteLine($"PASS  {test.Name}"); }
    catch (Exception ex) { failures.Add($"{test.Name}: {ex.Message}"); Console.WriteLine($"FAIL  {test.Name}\n      {ex}"); }
}

Console.WriteLine($"\n{tests.Length - failures.Count}/{tests.Length} tests passed.");
if (failures.Count > 0) Environment.Exit(1);

static async Task OpenMeteoParsing()
{
    const string json = """
    {
      "current":{"time":"2026-08-28T12:15","temperature_2m":72.5,"relative_humidity_2m":50,"apparent_temperature":73.0,"is_day":1,"weather_code":1,"surface_pressure":1015.2,"wind_speed_10m":8.0,"wind_direction_10m":180,"wind_gusts_10m":14.0},
      "hourly":{"time":["2026-08-28T00:00","2026-08-28T12:00","2026-08-28T13:00","2026-08-28T14:00"],"temperature_2m":[60,72.5,74,75],"dew_point_2m":[20,61,54,55],"precipitation_probability":[0,10,20,30],"weather_code":[0,1,2,2],"visibility":[1000,16000,15000,14000],"surface_pressure":[1020,1015,1014,1014],"uv_index":[0,5,6,5]},
      "minutely_15":{"time":["2026-08-28T12:00","2026-08-28T12:15"],"precipitation":[0,0.1],"precipitation_probability":[10,20],"rain":[0,0.1],"snowfall":[0,0],"weather_code":[1,51]},
      "daily":{"time":["2026-08-28"],"temperature_2m_max":[78],"temperature_2m_min":[60],"weather_code":[45],"precipitation_probability_max":[30],"sunrise":["2026-08-28T06:10"],"sunset":["2026-08-28T19:28"]}
    }
    """;
    var attempts = new ConcurrentDictionary<string, int>();
    var handler = new StaticHandler(request =>
    {
        var key = request.RequestUri!.AbsoluteUri;
        var attempt = attempts.AddOrUpdate(key, 1, (_, value) => value + 1);
        return attempt == 1 ? Json("Unexpected error while streaming data: allEndpointsUnavailable") : Json(json);
    });
    var service = new OpenMeteoService(new HttpClient(handler));
    var location = new LocationResult("Test City", "CT", "United States", 41.5, -72.0);
    var result = await service.GetWeatherAsync(location, false, CancellationToken.None);
    Equal(72.5, result.Current.Temperature, "current temperature");
    Near(53, result.Current.DewPoint, .2, "current calculated dew point");
    Near(16, result.Current.Visibility ?? -1, .01, "nearest-hour visibility");
    Near(5, result.Current.UvIndex ?? -1, .01, "nearest-hour UV index");
    Equal(3, result.Hourly.Count, "hour count");
    Equal(2, result.Minutely15.Count, "15-minute count");
    Equal(2, result.Daily[0].WeatherCode, "representative daytime weather code");
    Equal(4, attempts.Count, "split request count");
    Equal(8, handler.RequestCount, "transient response retry count");
}

static async Task OpenMeteoKnownCities()
{
    const string json = """[{"current":{"temperature_2m":68.4}},{"current":{"temperature_2m":71.2}}]""";
    var requestedUris = new ConcurrentQueue<string>();
    var handler = new StaticHandler(request =>
    {
        requestedUris.Enqueue(request.RequestUri!.AbsoluteUri);
        return Json(json);
    });
    var service = new OpenMeteoService(new HttpClient(handler));
    var center = new LocationResult("Center", "CT", "United States", 41.5, -72.0);
    IReadOnlyList<NearbyTemperature> known =
    [
        new("Hartford", 41.7658, -72.6734, 65, "°F", 120000),
        new("Providence", 41.8240, -71.4128, 66, "°F", 190000)
    ];
    var result = await service.GetNearbyTemperaturesAsync(center, false, known, CancellationToken.None);
    Equal(2, result.Count, "nearby city count");
    Equal("Hartford", result[0].Name, "first city name");
    Near(68.4, result[0].Temperature, .01, "first city updated temperature");
    Equal("Providence", result[1].Name, "second city name");
    Equal(1, handler.RequestCount, "single batch temperature request");
}

static async Task OpenMeteoDateLineCities()
{
    var requested = "";
    var service = new OpenMeteoService(new HttpClient(new StaticHandler(request =>
    {
        requested = request.RequestUri!.AbsoluteUri;
        return new(HttpStatusCode.ServiceUnavailable);
    })));
    // Labasa, Fiji (179.36 E) is about 80 km from this point on the other side of the date line.
    try { await service.GetNearbyTemperaturesAsync(new("Taveuni", "", "Fiji", -16.8, -179.9), true, CancellationToken.None); }
    catch (HttpRequestException) { }
    Equal(true, requested.Contains("179.36", StringComparison.Ordinal), "city across the date line requested");
}

static async Task NwsNarrativePointCache()
{
    var folder = TempFolder();
    try
    {
        var location = new LocationResult("Hartford", "CT", "United States", 41.7658, -72.6734);
        var pointJson = """{"properties":{"forecast":"https://api.weather.gov/gridpoints/BOX/20,30/forecast"}}""";
        var forecastJson = """{"properties":{"periods":[{"startTime":"2026-12-21T08:00:00-05:00","isDaytime":true,"detailedForecast":"Sunny with a high near 45."}]}}""";
        var pointCalls = 0;
        var forecastCalls = 0;
        var handler = new StaticHandler(request =>
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (uri.Contains("/points/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref pointCalls);
                return Json(pointJson);
            }
            Interlocked.Increment(ref forecastCalls);
            return Json(forecastJson);
        });

        var first = new NwsForecastNarrativeService(new HttpClient(handler), folder);
        var narratives1 = await first.GetDailyNarrativesAsync(location, CancellationToken.None);
        Equal(1, narratives1.Count, "first fetch narrative count");
        Equal(1, pointCalls, "initial point lookup");
        Equal(1, forecastCalls, "initial forecast lookup");

        // Wait briefly for the background point-cache save to land on disk.
        var pointsPath = Path.Combine(folder, "points.json");
        for (var i = 0; i < 40 && !File.Exists(pointsPath); i++) await Task.Delay(25);
        Equal(true, File.Exists(pointsPath), "point cache persisted to disk");

        // A brand-new service instance (cold app launch) must skip /points/ and fetch the forecast directly.
        var second = new NwsForecastNarrativeService(new HttpClient(handler), folder);
        var narratives2 = await second.GetDailyNarrativesAsync(location, CancellationToken.None);
        Equal(1, narratives2.Count, "second fetch narrative count");
        Equal(1, pointCalls, "cached point lookup skipped on cold launch");
        Equal(2, forecastCalls, "forecast still fetched fresh");
    }
    finally { DeleteTempFolder(folder); }
}

static async Task NoaaTideLookupCache()
{
    var folder = TempFolder();
    try
    {
        var location = new LocationResult("Tampa", "FL", "United States", 27.95, -82.46);
        // Seed a full >1000-station catalog response so lookup persistence activates.
        var catalogStations = new List<object> { new { id = "8726520", name = "ST PETERSBURG", state = "FL", lat = 27.76, lng = -82.627 } };
        for (var i = 0; i < 1010; i++)
            catalogStations.Add(new { id = $"900{i:0000}", name = $"Station {i}", state = "CA", lat = 34.0 + (i * 0.001), lng = -118.5 });
        var catalogJson = JsonSerializer.Serialize(new { stations = catalogStations });
        var predictionJson = $"{{\"predictions\":[{{\"t\":\"{DateTime.Now.AddHours(2):yyyy-MM-dd HH:mm}\",\"v\":\"1.8\",\"type\":\"H\"}}]}}";
        var catalogCalls = 0;
        var predictionCalls = 0;
        var handler = new StaticHandler(request =>
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (uri.Contains("stations.json", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref catalogCalls);
                return Json(catalogJson);
            }
            Interlocked.Increment(ref predictionCalls);
            return Json(predictionJson);
        });

        var first = new NoaaTideService(new HttpClient(handler), folder);
        var snapshot1 = await first.GetAsync(location, null, CancellationToken.None);
        Equal("8726520", snapshot1.Station.Id, "resolved nearest FL station");
        Equal(1, catalogCalls, "initial catalog fetch");
        Equal(1, predictionCalls, "initial prediction call");

        var lookupPath = Path.Combine(folder, "station-lookup.json");
        for (var i = 0; i < 40 && !File.Exists(lookupPath); i++) await Task.Delay(25);
        Equal(true, File.Exists(lookupPath), "station lookup persisted");

        // A fresh service instance (cold launch) must resolve cached tides and live tides without touching stations.json.
        var second = new NoaaTideService(new HttpClient(handler), folder);
        var (nearCached, cachedSnapshot) = await second.TryGetCachedAsync(location, null);
        Equal(true, nearCached, "cached near-station flag");
        Equal("8726520", cachedSnapshot?.Station.Id, "cached station snapshot");
        var nearLive = await second.IsNearStationAsync(location, 180, CancellationToken.None);
        Equal(true, nearLive, "live near-station from lookup cache");
        var snapshot2 = await second.GetAsync(location, null, CancellationToken.None);
        Equal("8726520", snapshot2.Station.Id, "live station from lookup cache");
        Equal(1, catalogCalls, "cold launch skipped catalog request");
        Equal(2, predictionCalls, "live prediction fetched directly");
    }
    finally { DeleteTempFolder(folder); }
}

static async Task NoaaTideCatalogSharedCancellation()
{
    var folder = TempFolder();
    try
    {
        var stations = Enumerable.Range(0, 1010).Select(i => new { id = $"900{i:0000}", name = $"Station {i}", state = "CA", lat = 34.0, lng = -118.5 });
        var catalogJson = JsonSerializer.Serialize(new { stations });
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var handler = new StaticHandler(_ => { started.Set(); release.Wait(TimeSpan.FromSeconds(10)); return Json(catalogJson); });
        var service = new NoaaTideService(new HttpClient(handler), folder);

        // Changing location cancels the first load while the new location waits on the same download.
        using var previousLocation = new CancellationTokenSource();
        var first = service.GetStationsAsync(previousLocation.Token);
        Equal(true, started.Wait(TimeSpan.FromSeconds(10)), "catalog download started");
        var second = service.GetStationsAsync(CancellationToken.None);
        previousLocation.Cancel();
        release.Set();

        Equal(1010, (await second).Count, "second caller still receives the catalog");
        try { await first; throw new InvalidOperationException("The cancelled caller should not receive a result."); }
        catch (OperationCanceledException) { }
        Equal(1, handler.RequestCount, "catalog downloaded once");
    }
    finally { DeleteTempFolder(folder); }
}

static async Task NoaaTideFallbackDoesNotPoisonLookup()
{
    var folder = TempFolder();
    try
    {
        // Florida is >180 km from the 10 built-in Northeast fallback stations.
        var tampa = new LocationResult("Tampa", "FL", "United States", 27.95, -82.46);
        var offline = new NoaaTideService(new HttpClient(new StaticHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))), folder);
        var (nearCached, _) = await offline.TryGetCachedAsync(tampa, null);
        Equal(false, nearCached, "cached check without catalog sees no nearby built-in station");
        await Task.Delay(100);
        Equal(false, File.Exists(Path.Combine(folder, "station-lookup.json")), "built-in fallback must not write station-lookup.json");
    }
    finally { DeleteTempFolder(folder); }
}

static async Task HrrrDiskCache()
{
    var folder = TempFolder();
    try
    {
        var handler = new StaticHandler(_ => throw new InvalidOperationException("Network should not be called when disk cache is fresh."));
        var key = "41.5_-72.0";
        var futureTime = DateTimeOffset.UtcNow.AddHours(1);
        var expiredTime = DateTimeOffset.UtcNow.AddHours(-2);
        var payload = new
        {
            SavedAt = DateTimeOffset.UtcNow,
            Frames = new[]
            {
                new HrrrRadarFrame(expiredTime, "data:image/png;base64,old", [[38, -76], [44, -67]]),
                new HrrrRadarFrame(futureTime, "data:image/png;base64,fresh", [[38, -76], [44, -67]])
            }
        };
        await File.WriteAllTextAsync(Path.Combine(folder, $"{key}.json"), JsonSerializer.Serialize(payload));

        var service = new HrrrRadarService(new HttpClient(handler), folder);
        var frames = await service.GetFramesAsync(41.5, -72.0);
        Equal(1, frames.Count, "only future cached frame returned");
        Equal("data:image/png;base64,fresh", frames[0].Image, "fresh frame image");
        Equal(0, handler.RequestCount, "no NOMADS network request made");
    }
    finally { DeleteTempFolder(folder); }
}

static async Task HrrrCorruptDiskCacheRecovers()
{
    var folder = TempFolder();
    try
    {
        var key = "41.5_-72.0";
        // Structurally corrupt JSON: fresh SavedAt with null Frames.
        await File.WriteAllTextAsync(Path.Combine(folder, $"{key}.json"), $$"""{"SavedAt":"{{DateTimeOffset.UtcNow:O}}","Frames":null}""");
        var handler = new StaticHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var service = new HrrrRadarService(new HttpClient(handler), folder);
        var live = await service.GetFramesAsync(41.5, -72.0);
        Equal(0, live.Count, "falls through to NOMADS without throwing");
        Equal(true, handler.RequestCount > 0, "network probe attempted after corrupt disk cache");
    }
    finally { DeleteTempFolder(folder); }
}

static async Task NwsAlertParsing()
{
    const string json = """{"features":[{"id":"alert-1","properties":{"event":"Flood Warning","headline":"Flood Warning issued","severity":"Severe","effective":"2026-08-28T12:00:00-04:00","expires":"2026-08-28T18:00:00-04:00","description":"Flooding is occurring.","instruction":"Move to higher ground."}}]}""";
    var handler = new StaticHandler(_ => Json(json));
    var service = new NwsAlertService(new HttpClient(handler));
    var alerts = await service.GetActiveAsync(new("Test City", "CT", "United States", 41.5, -72), CancellationToken.None);
    Equal(1, alerts.Count, "alert count");
    Equal("Flood Warning", alerts[0].Event, "alert event");
    var outsideUs = await service.GetActiveAsync(new("Toronto", "ON", "Canada", 43.65, -79.38), CancellationToken.None);
    Equal(0, outsideUs.Count, "non-US alert count");
    Equal(1, handler.RequestCount, "NWS request count");
}

static async Task CacheFallback()
{
    var folder = TempFolder();
    try
    {
        var location = new LocationResult("Cache City", "CT", "United States", 41.5, -72);
        var snapshot = Snapshot(location);
        var provider = new CachedWeatherProvider(new SequenceWeatherProvider(snapshot), folder);
        var first = await provider.GetWeatherAsync(location, false, CancellationToken.None);
        Equal(false, provider.LastResultWasCached, "first request cache flag");
        Equal(70d, first.Current.Temperature, "live result");
        var fallback = await provider.GetWeatherAsync(location, false, CancellationToken.None);
        Equal(true, provider.LastResultWasCached, "fallback cache flag");
        Equal(70d, fallback.Current.Temperature, "cached result");
    }
    finally { Directory.Delete(folder, true); }
}

static async Task SettingsMigration()
{
    var folder = TempFolder();
    try
    {
        var path = Path.Combine(folder, "settings.json");
        await File.WriteAllTextAsync(path, """{"TideStationId":"8461490","DefaultLocation":{"Name":"New London","AdminArea":"CT","Country":"United States","Latitude":41.355,"Longitude":-72.09},"SavedLocations":[],"TideStationOverrides":{}}""");
        var migrated = new SettingsService(path);
        Equal(null, migrated.Current.TideStationId, "legacy tide override cleared");
        Equal("8461490", migrated.Current.TideStationOverrides[migrated.Current.DefaultLocation.StorageKey], "legacy tide override migrated");

        var second = new LocationResult("Tampa", "FL", "United States", 27.95, -82.46);
        var overrides = new Dictionary<string, string>(migrated.Current.TideStationOverrides) { [second.StorageKey] = "8726520" };
        await migrated.SaveAsync(migrated.Current with { TideStationOverrides = overrides });
        var reloaded = new SettingsService(path);
        Equal("8461490", reloaded.Current.TideStationOverrides[migrated.Current.DefaultLocation.StorageKey], "first location override");
        Equal("8726520", reloaded.Current.TideStationOverrides[second.StorageKey], "second location override");
    }
    finally { Directory.Delete(folder, true); }
}

static WeatherSnapshot Snapshot(LocationResult location) => new(location,
    new(70, 70, 50, 50, 5, 180, null, 10, 1015, 4, 1, true, DateTime.Now),
    [new(DateTime.Now, 70, 1, 10, 50)],
    [new(DateTime.Today, 75, 60, 1, 10, DateTime.Today.AddHours(6), DateTime.Today.AddHours(19))]);

static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
static string TempFolder() { var path = Path.Combine(Path.GetTempPath(), "ForecastCenterTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
static void DeleteTempFolder(string folder)
{
    for (var attempt = 0; attempt < 10; attempt++)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); return; }
        catch (IOException) when (attempt < 9) { Thread.Sleep(40); }
        catch { return; }
    }
}
static void Equal<T>(T expected, T actual, string name) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"{name}: expected {expected}, got {actual}"); }
static void Near(double expected, double actual, double tolerance, string name) { if (Math.Abs(expected - actual) > tolerance) throw new InvalidOperationException($"{name}: expected {expected} ± {tolerance}, got {actual}"); }

sealed class StaticHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
{
    private int _requestCount;
    public int RequestCount => _requestCount;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) { Interlocked.Increment(ref _requestCount); return Task.FromResult(response(request)); }
}

sealed class SequenceWeatherProvider(WeatherSnapshot snapshot) : IWeatherProvider
{
    private int _calls;
    public Task<WeatherSnapshot> GetWeatherAsync(LocationResult location, bool metric, CancellationToken cancellationToken) =>
        ++_calls == 1 ? Task.FromResult(snapshot) : Task.FromException<WeatherSnapshot>(new HttpRequestException("offline"));
}
