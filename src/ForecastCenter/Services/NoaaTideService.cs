using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ForecastCenter.Models;

namespace ForecastCenter.Services;

public sealed class NoaaTideService(HttpClient http, string? cacheFolder = null)
{
    private const string StationCatalogUrl = "https://api.tidesandcurrents.noaa.gov/mdapi/prod/webapi/stations.json?type=tidepredictions&units=english";
    private static readonly TimeSpan CatalogTtl = TimeSpan.FromDays(30);
    public static IReadOnlyList<TideStation> Stations { get; } =
    [
        new("8461490", "New London", "CT", 41.355, -72.090),
        new("8465705", "New Haven", "CT", 41.283, -72.908),
        new("8467150", "Bridgeport", "CT", 41.175, -73.181),
        new("8454000", "Providence", "RI", 41.807, -71.401),
        new("8452660", "Newport", "RI", 41.505, -71.327),
        new("8458022", "Charlestown — Weekapaug Point", "RI", 41.3283, -71.7617),
        new("8510560", "Montauk", "NY", 41.048, -71.960),
        new("8518750", "The Battery", "NY", 40.700, -74.014),
        new("8443970", "Boston", "MA", 42.354, -71.053),
        new("8418150", "Portland", "ME", 43.658, -70.245)
    ];

    private readonly string _cacheFolder = cacheFolder ?? Path.Combine(AppIdentity.DataRoot, "cache", "tides");
    private readonly object _sync = new();
    private readonly SemaphoreSlim _lookupWriteGate = new(1, 1);
    private IReadOnlyList<TideStation>? _stationCatalog;
    private Task<IReadOnlyList<TideStation>>? _stationCatalogTask;
    private Dictionary<string, StationLookupEntry>? _stationLookups;
    public TideCatalogStatus CatalogStatus { get; private set; } = new(0, null, false, false);

    public Task<IReadOnlyList<TideStation>> GetStationsAsync(CancellationToken ct, bool forceRefresh = false)
    {
        lock (_sync)
        {
            if (!forceRefresh && _stationCatalog is not null) return Task.FromResult(_stationCatalog);
            if (!forceRefresh && _stationCatalogTask is { IsFaulted: false } pending) return pending.WaitAsync(ct);
            // The catalog is ~3,500 stations; parse it once on the thread pool so the UI
            // thread never stalls while the dashboard is animating in. Callers share the load, so
            // cancelling one (a location change) only ends that caller's wait.
            var task = Task.Run(() => LoadStationsAsync(forceRefresh));
            if (!forceRefresh) _stationCatalogTask = task;
            return task.WaitAsync(ct);
        }
    }

    /// <summary>
    /// Resolves tide visibility and the last saved predictions from disk only, so a
    /// cached launch shows the tide card in its final state without a network round trip
    /// or parsing the full 3,500-station catalog on every launch.
    /// </summary>
    public async Task<(bool NearStation, TideSnapshot? Snapshot)> TryGetCachedAsync(LocationResult location, string? stationOverride)
    {
        try
        {
            return await Task.Run(async () =>
            {
                if (!string.IsNullOrWhiteSpace(stationOverride))
                {
                    var snapshot = await TryReadSnapshotAsync(stationOverride);
                    return (true, snapshot);
                }

                var lookup = await TryGetFreshLookupAsync(location.StorageKey);
                if (lookup is not null)
                {
                    if (lookup.Station is null || lookup.DistanceKm > 180) return (false, null);
                    return (true, await TryReadSnapshotAsync(lookup.Station.Id));
                }

                var diskCatalog = await TryReadCatalogFromDiskAsync();
                var stations = diskCatalog ?? Stations;
                if (stations.Count == 0) return (false, (TideSnapshot?)null);
                var (nearest, distance) = FindNearestStation(stations, location);
                if (nearest is null) return (false, null);
                // Only persist the nearest-station lookup when resolved from a fresh full NOAA catalog;
                // the 10-station built-in fallback only covers the Northeast and must not suppress tides elsewhere.
                if (diskCatalog is not null)
                    SaveLookup(location.StorageKey, new(nearest, distance, DateTimeOffset.UtcNow));
                if (distance > 180) return (false, null);
                return (true, await TryReadSnapshotAsync(nearest.Id));
            });
        }
        catch { return (true, null); }
    }

    private async Task<IReadOnlyList<TideStation>?> TryReadCatalogFromDiskAsync()
    {
        lock (_sync)
        {
            if (_stationCatalog is not null && !CatalogStatus.RefreshFailed && _stationCatalog.Count > 1000)
                return _stationCatalog;
        }
        var catalogPath = Path.Combine(_cacheFolder, "noaa-tide-stations.json");
        if (!File.Exists(catalogPath) || DateTime.UtcNow - File.GetLastWriteTimeUtc(catalogPath) >= CatalogTtl)
            return null;
        try
        {
            var cached = JsonSerializer.Deserialize<List<TideStation>>(await File.ReadAllTextAsync(catalogPath));
            if (cached is { Count: > 1000 })
            {
                var updated = File.GetLastWriteTime(catalogPath);
                lock (_sync)
                {
                    _stationCatalog ??= cached;
                    if (CatalogStatus.StationCount == 0) CatalogStatus = new(cached.Count, updated, true, false);
                }
                return cached;
            }
        }
        catch { }
        return null;
    }

    private async Task<IReadOnlyList<TideStation>> LoadStationsAsync(bool forceRefresh)
    {
        var cachePath = Path.Combine(_cacheFolder, "noaa-tide-stations.json");
        try
        {
            if (!forceRefresh && File.Exists(cachePath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(cachePath) < CatalogTtl)
            {
                var cached = JsonSerializer.Deserialize<List<TideStation>>(await File.ReadAllTextAsync(cachePath));
                if (cached is { Count: > 1000 })
                {
                    CatalogStatus = new(cached.Count, File.GetLastWriteTime(cachePath), true, false);
                    lock (_sync) _stationCatalog = cached;
                    return cached;
                }
            }

            var response = await http.GetFromJsonAsync<StationResponse>(StationCatalogUrl)
                ?? throw new InvalidOperationException("NOAA returned no tide-station metadata.");
            var stations = response.Stations
                .Where(item => !string.IsNullOrWhiteSpace(item.Id) && !string.IsNullOrWhiteSpace(item.Name))
                .Select(item => new TideStation(item.Id, NormalizeName(item.Name), string.IsNullOrWhiteSpace(item.State) ? "US" : item.State, item.Latitude, item.Longitude))
                .DistinctBy(item => item.Id)
                .ToList();
            if (stations.Count < 1000) throw new InvalidOperationException("NOAA returned an incomplete tide-station catalog.");
            Directory.CreateDirectory(_cacheFolder);
            await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(stations));
            CatalogStatus = new(stations.Count, DateTimeOffset.Now, false, false);
            lock (_sync)
            {
                _stationCatalog = stations;
                _stationCatalogTask = null;
            }
            if (forceRefresh) ClearLookups();
            return stations;
        }
        catch
        {
            try
            {
                if (File.Exists(cachePath) && JsonSerializer.Deserialize<List<TideStation>>(await File.ReadAllTextAsync(cachePath)) is { Count: > 0 } cached)
                {
                    CatalogStatus = new(cached.Count, File.GetLastWriteTime(cachePath), true, true);
                    lock (_sync) _stationCatalog = cached;
                    return cached;
                }
            }
            catch { }
            CatalogStatus = new(Stations.Count, null, false, true);
            lock (_sync) _stationCatalog = Stations;
            return Stations;
        }
    }

    public async Task<IReadOnlyList<TideStation>> RefreshStationsAsync(CancellationToken ct) => await GetStationsAsync(ct, true);

    public async Task<bool> IsNearStationAsync(LocationResult location, double maximumDistanceKm, CancellationToken ct)
    {
        var lookup = await TryGetFreshLookupAsync(location.StorageKey);
        if (lookup is not null) return lookup.Station is not null && lookup.DistanceKm <= maximumDistanceKm;

        var stations = await GetStationsAsync(ct);
        if (stations.Count == 0) return false;
        var (nearest, distance) = FindNearestStation(stations, location);
        if (nearest is not null && stations.Count > 1000 && !CatalogStatus.RefreshFailed) SaveLookup(location.StorageKey, new(nearest, distance, DateTimeOffset.UtcNow));
        return nearest is not null && distance <= maximumDistanceKm;
    }

    public async Task<TideSnapshot> GetAsync(LocationResult location, string? stationOverride, CancellationToken ct)
    {
        var station = await ResolveStationAsync(location, stationOverride, ct);
        var cachePath = Path.Combine(_cacheFolder, $"{station.Id}.json");
        try
        {
            var url = "https://api.tidesandcurrents.noaa.gov/api/prod/datagetter" +
                      $"?product=predictions&application=ForecastCenter&station={station.Id}&datum=MLLW" +
                      $"&time_zone=lst_ldt&units=english&interval=hilo&format=json&begin_date={DateTime.Now:yyyyMMdd}&range=48";
            var response = await http.GetFromJsonAsync<PredictionResponse>(url, ct)
                ?? throw new InvalidOperationException("NOAA returned no tide data.");
            var predictions = response.Predictions
                .Select(item => new TidePrediction(DateTime.ParseExact(item.Time, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), double.Parse(item.Height, CultureInfo.InvariantCulture), item.Type == "H"))
                .Where(item => item.Time >= DateTime.Now.AddHours(-2))
                .ToList();
            var snapshot = new TideSnapshot(station, predictions, DateTimeOffset.Now);
            await Task.Run(async () =>
            {
                Directory.CreateDirectory(_cacheFolder);
                await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(snapshot), ct);
            }, ct);
            return snapshot;
        }
        catch when (!ct.IsCancellationRequested && File.Exists(cachePath))
        {
            return await TryReadSnapshotAsync(station.Id)
                ?? throw new InvalidOperationException("The cached tide data could not be read.");
        }
    }

    private async Task<TideStation> ResolveStationAsync(LocationResult location, string? stationOverride, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(stationOverride))
        {
            IReadOnlyList<TideStation>? catalog;
            lock (_sync) catalog = _stationCatalog;
            if (catalog?.FirstOrDefault(item => item.Id == stationOverride) is { } inCatalog) return inCatalog;
            if (Stations.FirstOrDefault(item => item.Id == stationOverride) is { } builtIn) return builtIn;
            if ((await TryReadSnapshotAsync(stationOverride))?.Station is { } fromSnapshot) return fromSnapshot;
        }
        else if (await TryGetFreshLookupAsync(location.StorageKey) is { Station: { } known })
        {
            return known;
        }

        var stations = await GetStationsAsync(ct);
        if (!string.IsNullOrWhiteSpace(stationOverride) && stations.FirstOrDefault(item => item.Id == stationOverride) is { } match)
            return match;
        var (nearest, distance) = FindNearestStation(stations, location);
        if (nearest is null) throw new InvalidOperationException("No NOAA tide stations are available.");
        if (string.IsNullOrWhiteSpace(stationOverride) && stations.Count > 1000 && !CatalogStatus.RefreshFailed)
            SaveLookup(location.StorageKey, new(nearest, distance, DateTimeOffset.UtcNow));
        return nearest;
    }

    private async Task<TideSnapshot?> TryReadSnapshotAsync(string stationId)
    {
        var cachePath = Path.Combine(_cacheFolder, $"{stationId}.json");
        if (!File.Exists(cachePath)) return null;
        try { return JsonSerializer.Deserialize<TideSnapshot>(await File.ReadAllTextAsync(cachePath)); }
        catch { return null; }
    }

    private async Task<StationLookupEntry?> TryGetFreshLookupAsync(string locationKey)
    {
        var lookups = await EnsureLookupsLoadedAsync();
        lock (_sync)
        {
            if (lookups.TryGetValue(locationKey, out var entry) && DateTimeOffset.UtcNow - entry.CheckedAt < CatalogTtl)
                return entry;
        }
        return null;
    }

    private async Task<Dictionary<string, StationLookupEntry>> EnsureLookupsLoadedAsync()
    {
        lock (_sync)
        {
            if (_stationLookups is not null) return _stationLookups;
        }
        var path = Path.Combine(_cacheFolder, "station-lookup.json");
        Dictionary<string, StationLookupEntry>? loaded = null;
        if (File.Exists(path))
        {
            try { loaded = JsonSerializer.Deserialize<Dictionary<string, StationLookupEntry>>(await File.ReadAllTextAsync(path)); }
            catch { }
        }
        lock (_sync) return _stationLookups ??= loaded ?? [];
    }

    private void SaveLookup(string locationKey, StationLookupEntry entry)
    {
        lock (_sync)
        {
            _stationLookups ??= [];
            _stationLookups[locationKey] = entry;
            while (_stationLookups.Count > 32)
            {
                var oldest = _stationLookups.OrderBy(pair => pair.Value.CheckedAt).First().Key;
                _stationLookups.Remove(oldest);
            }
        }
        PersistLookupsAsync();
    }

    private void ClearLookups()
    {
        lock (_sync) _stationLookups = [];
        PersistLookupsAsync();
    }

    private void PersistLookupsAsync()
    {
        var path = Path.Combine(_cacheFolder, "station-lookup.json");
        _ = Task.Run(async () =>
        {
            await _lookupWriteGate.WaitAsync();
            try
            {
                Dictionary<string, StationLookupEntry> snapshot;
                lock (_sync) snapshot = new Dictionary<string, StationLookupEntry>(_stationLookups ?? []);
                if (snapshot.Count == 0)
                {
                    if (File.Exists(path)) File.Delete(path);
                    return;
                }
                Directory.CreateDirectory(_cacheFolder);
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(snapshot));
            }
            catch { }
            finally { _lookupWriteGate.Release(); }
        });
    }

    private static (TideStation? Station, double DistanceKm) FindNearestStation(IReadOnlyList<TideStation> stations, LocationResult location)
    {
        TideStation? nearest = null;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < stations.Count; i++)
        {
            var candidate = stations[i];
            var distance = DistanceKm(location.Latitude, location.Longitude, candidate.Latitude, candidate.Longitude);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                nearest = candidate;
            }
        }
        return (nearest, bestDistance);
    }

    private static string NormalizeName(string name) => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(name.Trim().ToLowerInvariant());

    private static double DistanceKm(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        const double radius = 6371;
        var lat1 = latitude1 * Math.PI / 180;
        var lat2 = latitude2 * Math.PI / 180;
        var dLat = lat2 - lat1;
        var dLon = (longitude2 - longitude1) * Math.PI / 180;
        var h = Math.Pow(Math.Sin(dLat / 2), 2) + Math.Cos(lat1) * Math.Cos(lat2) * Math.Pow(Math.Sin(dLon / 2), 2);
        return radius * 2 * Math.Asin(Math.Sqrt(h));
    }

    private sealed record StationLookupEntry(TideStation? Station, double DistanceKm, DateTimeOffset CheckedAt);
    private sealed record PredictionResponse([property: JsonPropertyName("predictions")] List<PredictionDto> Predictions);
    private sealed record PredictionDto([property: JsonPropertyName("t")] string Time, [property: JsonPropertyName("v")] string Height, [property: JsonPropertyName("type")] string Type);
    private sealed record StationResponse([property: JsonPropertyName("stations")] List<StationDto> Stations);
    private sealed record StationDto(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("lat")] double Latitude,
        [property: JsonPropertyName("lng")] double Longitude);
}

public sealed record TideCatalogStatus(int StationCount, DateTimeOffset? UpdatedAt, bool UsingCache, bool RefreshFailed);
