using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ForecastCenter.Models;

namespace ForecastCenter.Services;

public sealed class NwsForecastNarrativeService(HttpClient http, string? cacheFolder = null) : IForecastNarrativeService
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _pointWriteGate = new(1, 1);
    private Dictionary<string, CachedPointUrl>? _pointCache;
    private readonly string _cacheFolder = cacheFolder ?? Path.Combine(AppIdentity.DataRoot, "cache", "narratives");

    public async Task<IReadOnlyDictionary<DateOnly, string>> GetDailyNarrativesAsync(LocationResult location, CancellationToken ct)
    {
        if (!IsUnitedStates(location)) return new Dictionary<DateOnly, string>();
        var key = $"{location.Latitude:F3},{location.Longitude:F3}";
        var forecastUrl = await GetForecastUrlAsync(key, location, ct);
        var forecast = await http.GetFromJsonAsync<ForecastResponse>(forecastUrl, ct);
        var narratives = forecast?.Properties.Periods
            .Where(x => x.IsDaytime && !string.IsNullOrWhiteSpace(x.DetailedForecast))
            .GroupBy(x => DateOnly.FromDateTime(x.StartTime.LocalDateTime))
            .ToDictionary(x => x.Key, x => x.First().DetailedForecast!) ?? new Dictionary<DateOnly, string>();
        SaveCache(location, narratives);
        return narratives;
    }

    private async Task<string> GetForecastUrlAsync(string key, LocationResult location, CancellationToken ct)
    {
        var points = await EnsurePointCacheLoadedAsync();
        lock (_sync)
        {
            if (points.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow && !string.IsNullOrWhiteSpace(cached.Url))
                return cached.Url;
        }

        var point = await http.GetFromJsonAsync<PointResponse>($"https://api.weather.gov/points/{location.Latitude:F4},{location.Longitude:F4}", ct);
        var url = point?.Properties.Forecast ?? throw new InvalidOperationException("NWS did not provide a forecast URL for this location.");
        var entry = new CachedPointUrl(url, DateTimeOffset.UtcNow.AddDays(7));
        lock (_sync)
        {
            points[key] = entry;
            while (points.Count > 32)
            {
                var oldest = points.OrderBy(pair => pair.Value.Expires).First().Key;
                points.Remove(oldest);
            }
        }
        SavePointCache();
        return url;
    }

    private async Task<Dictionary<string, CachedPointUrl>> EnsurePointCacheLoadedAsync()
    {
        lock (_sync)
        {
            if (_pointCache is not null) return _pointCache;
        }
        var path = Path.Combine(_cacheFolder, "points.json");
        Dictionary<string, CachedPointUrl>? loaded = null;
        if (File.Exists(path))
        {
            try { loaded = JsonSerializer.Deserialize<Dictionary<string, CachedPointUrl>>(await File.ReadAllTextAsync(path)); }
            catch { }
        }
        lock (_sync) return _pointCache ??= loaded ?? [];
    }

    private void SavePointCache()
    {
        var path = Path.Combine(_cacheFolder, "points.json");
        _ = Task.Run(async () =>
        {
            await _pointWriteGate.WaitAsync();
            try
            {
                Dictionary<string, CachedPointUrl> snapshot;
                lock (_sync) snapshot = new Dictionary<string, CachedPointUrl>(_pointCache ?? []);
                Directory.CreateDirectory(_cacheFolder);
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(snapshot));
            }
            catch { }
            finally { _pointWriteGate.Release(); }
        });
    }

    /// <summary>Reads the last saved narratives so a cached launch shows the same text the refresh will.</summary>
    public async Task<IReadOnlyDictionary<DateOnly, string>> TryGetCachedAsync(LocationResult location)
    {
        if (!IsUnitedStates(location)) return new Dictionary<DateOnly, string>();
        var path = CachePath(location);
        try
        {
            return await Task.Run(async () =>
            {
                if (!File.Exists(path)) return new Dictionary<DateOnly, string>();
                var values = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(path)) ?? [];
                return values
                    .Where(item => DateOnly.TryParseExact(item.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    .ToDictionary(item => DateOnly.ParseExact(item.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture), item => item.Value);
            });
        }
        catch { return new Dictionary<DateOnly, string>(); }
    }

    private void SaveCache(LocationResult location, IReadOnlyDictionary<DateOnly, string> narratives)
    {
        var path = CachePath(location);
        var values = narratives.ToDictionary(item => item.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), item => item.Value);
        _ = Task.Run(async () =>
        {
            try
            {
                Directory.CreateDirectory(_cacheFolder);
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(values));
            }
            catch { }
        });
    }

    private string CachePath(LocationResult location) => Path.Combine(_cacheFolder, $"{location.Latitude:F3}_{location.Longitude:F3}.json");
    private static bool IsUnitedStates(LocationResult location) => location.Country.Contains("United States", StringComparison.OrdinalIgnoreCase) || location.Country == "US";

    private sealed record CachedPointUrl(string Url, DateTimeOffset Expires);
    private sealed record PointResponse([property: JsonPropertyName("properties")] PointProperties Properties);
    private sealed record PointProperties([property: JsonPropertyName("forecast")] string? Forecast);
    private sealed record ForecastResponse([property: JsonPropertyName("properties")] ForecastProperties Properties);
    private sealed record ForecastProperties([property: JsonPropertyName("periods")] List<ForecastPeriod> Periods);
    private sealed record ForecastPeriod([property: JsonPropertyName("startTime")] DateTimeOffset StartTime, [property: JsonPropertyName("isDaytime")] bool IsDaytime, [property: JsonPropertyName("detailedForecast")] string? DetailedForecast);
}
