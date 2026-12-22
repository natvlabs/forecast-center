using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Collections.Concurrent;
using System.Text.Json;
using GribSharp;

namespace ForecastCenter.Services;

public sealed record HrrrRadarFrame(DateTimeOffset Time, string Image, double[][] Bounds);

/// <summary>Downloads a small NOAA HRRR composite-reflectivity region and renders it for Leaflet.</summary>
public sealed class HrrrRadarService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(45);
    private const int MaxDiskCacheFiles = 2;
    private readonly HttpClient _http;
    private readonly string _cacheFolder;
    private readonly Dictionary<string, CacheEntry> _cache = [];
    private readonly Dictionary<string, Task<IReadOnlyList<HrrrRadarFrame>>> _inFlight = [];
    private readonly object _sync = new();
    private readonly SemaphoreSlim _diskCacheGate = new(1, 1);

    public HrrrRadarService(HttpClient? http = null, string? cacheFolder = null)
    {
        _http = http ?? HttpClients.Create(AppIdentity.NetworkUserAgent, TimeSpan.FromSeconds(18));
        _cacheFolder = cacheFolder ?? Path.Combine(AppIdentity.DataRoot, "cache", "hrrr");
    }

    public Task<IReadOnlyList<HrrrRadarFrame>> GetFramesAsync(
        double latitude,
        double longitude,
        CancellationToken cancellationToken = default)
    {
        if (latitude is < 21 or > 52 || longitude is < -135 or > -60) return Task.FromResult<IReadOnlyList<HrrrRadarFrame>>([]);

        var key = CacheKey(latitude, longitude);
        lock (_sync)
        {
            if (_cache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.SavedAt < CacheTtl)
            {
                var usable = FilterUsableFrames(cached.Frames);
                if (usable.Count > 0)
                {
                    TouchDiskCache(key);
                    return Task.FromResult<IReadOnlyList<HrrrRadarFrame>>(usable);
                }
            }
            // Overlapping refreshes (radar navigation plus a weather refresh) share one download.
            if (_inFlight.TryGetValue(key, out var pending)) return pending;
            // Run the whole fetch on the thread pool: GRIB decoding and PNG encoding are
            // CPU-heavy and previously resumed on the UI thread after each download.
            var task = Task.Run(() => FetchFramesAsync(latitude, longitude, key, cancellationToken), cancellationToken);
            _inFlight[key] = task;
            return task;
        }
    }

    private async Task<IReadOnlyList<HrrrRadarFrame>> FetchFramesAsync(
        double latitude,
        double longitude,
        string key,
        CancellationToken cancellationToken)
    {
        try { return await FetchFramesCoreAsync(latitude, longitude, key, cancellationToken); }
        finally { lock (_sync) _inFlight.Remove(key); }
    }

    private async Task<IReadOnlyList<HrrrRadarFrame>> FetchFramesCoreAsync(
        double latitude,
        double longitude,
        string key,
        CancellationToken cancellationToken)
    {
        var disk = await TryLoadDiskCacheAsync(key);
        if (disk is not null && DateTimeOffset.UtcNow - disk.SavedAt < CacheTtl)
        {
            var validDisk = FilterUsableFrames(disk.Frames);
            if (validDisk.Count > 0)
            {
                lock (_sync) _cache[key] = new(disk.SavedAt, validDisk);
                TouchDiskCache(key);
                return validDisk;
            }
        }

        var bounds = GetBounds(latitude, longitude);
        CacheEntry? cached;
        lock (_sync) _cache.TryGetValue(key, out cached);
        cached ??= disk;

        var probe = await FindLatestCycleAsync(bounds, cancellationToken);
        if (probe is null)
        {
            WriteDiagnostic("No available HRRR cycle was found.");
            return cached is null ? [] : FilterUsableFrames(cached.Frames);
        }

        var errors = new ConcurrentBag<string>();
        var downloads = Enumerable.Range(1, 7).Select(async hour =>
        {
            try
            {
                if (hour > 1) await Task.Delay((hour - 1) * 35, cancellationToken);
                var bytes = hour == 1
                    ? probe.FirstHour
                    : await _http.GetByteArrayAsync(BuildUrl(probe.Cycle, hour, bounds), cancellationToken);
                return Decode(bytes, bounds);
            }
            catch (Exception ex)
            {
                errors.Add($"f{hour:00}: {ex.GetType().Name}: {ex.Message}");
                return [];
            }
        });
        var groups = await Task.WhenAll(downloads);
        var frames = FilterUsableFrames(groups.SelectMany(group => group));
        WriteDiagnostic($"Cycle {probe.Cycle:yyyy-MM-dd HH}Z; decoded {groups.Sum(group => group.Count)}; " +
                        $"usable {frames.Count}; errors: {(errors.IsEmpty ? "none" : string.Join(" | ", errors))}");

        if (frames.Count > 0)
        {
            var entry = new CacheEntry(DateTimeOffset.UtcNow, frames);
            lock (_sync)
            {
                _cache[key] = entry;
                while (_cache.Count > 8) _cache.Remove(_cache.OrderBy(pair => pair.Value.SavedAt).First().Key);
            }
            SaveDiskCache(key, entry);
        }
        return frames.Count > 0 ? frames : (cached is null ? [] : FilterUsableFrames(cached.Frames));
    }

    private static List<HrrrRadarFrame> FilterUsableFrames(IEnumerable<HrrrRadarFrame>? source)
    {
        if (source is null) return [];
        var now = DateTimeOffset.UtcNow.AddMinutes(-5);
        var through = DateTimeOffset.UtcNow.AddHours(6.25);
        return source
            .Where(frame => frame is not null && !string.IsNullOrEmpty(frame.Image) && frame.Bounds is not null && frame.Time >= now && frame.Time <= through)
            .GroupBy(frame => frame.Time)
            .Select(group => group.First())
            .OrderBy(frame => frame.Time)
            .ToList();
    }

    private static string CacheKey(double latitude, double longitude) =>
        $"{Math.Round(latitude, 1).ToString("0.0", CultureInfo.InvariantCulture)}_{Math.Round(longitude, 1).ToString("0.0", CultureInfo.InvariantCulture)}";

    private string DiskCachePath(string key) => Path.Combine(_cacheFolder, $"{key}.json");

    private async Task<CacheEntry?> TryLoadDiskCacheAsync(string key)
    {
        var path = DiskCachePath(key);
        if (!File.Exists(path)) return null;
        try
        {
            var entry = JsonSerializer.Deserialize<CacheEntry>(await File.ReadAllTextAsync(path));
            return entry is { Frames: not null } ? entry : null;
        }
        catch { return null; }
    }

    private void TouchDiskCache(string key)
    {
        var path = DiskCachePath(key);
        _ = Task.Run(async () =>
        {
            await _diskCacheGate.WaitAsync();
            try
            {
                // LastWriteTimeUtc tracks LRU eviction order; freshness is checked via CacheEntry.SavedAt.
                if (File.Exists(path)) File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
            catch { }
            finally { _diskCacheGate.Release(); }
        });
    }

    private void SaveDiskCache(string key, CacheEntry entry)
    {
        var path = DiskCachePath(key);
        _ = Task.Run(async () =>
        {
            await _diskCacheGate.WaitAsync();
            try
            {
                Directory.CreateDirectory(_cacheFolder);
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(entry));
                var files = new DirectoryInfo(_cacheFolder)
                    .EnumerateFiles("*.json")
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .Skip(MaxDiskCacheFiles)
                    .ToList();
                foreach (var stale in files)
                {
                    try { stale.Delete(); }
                    catch { }
                }
            }
            catch { }
            finally { _diskCacheGate.Release(); }
        });
    }

    private async Task<CycleProbe?> FindLatestCycleAsync(RadarBounds bounds, CancellationToken cancellationToken)
    {
        var hour = new DateTimeOffset(DateTimeOffset.UtcNow.Year, DateTimeOffset.UtcNow.Month,
            DateTimeOffset.UtcNow.Day, DateTimeOffset.UtcNow.Hour, 0, 0, TimeSpan.Zero).AddHours(-1);
        for (var offset = 0; offset < 5; offset++)
        {
            var candidate = hour.AddHours(-offset);
            try
            {
                var bytes = await _http.GetByteArrayAsync(BuildUrl(candidate, 1, bounds), cancellationToken);
                if (bytes.Length > 1000 && bytes.AsSpan(0, 4).SequenceEqual("GRIB"u8)) return new(candidate, bytes);
            }
            catch when (!cancellationToken.IsCancellationRequested) { }
        }
        return null;
    }

    private static string BuildUrl(DateTimeOffset cycle, int forecastHour, RadarBounds bounds)
    {
        var culture = CultureInfo.InvariantCulture;
        return "https://nomads.ncep.noaa.gov/cgi-bin/filter_hrrr_sub.pl" +
               $"?dir=%2Fhrrr.{cycle:yyyyMMdd}%2Fconus" +
               $"&file=hrrr.t{cycle:HH}z.wrfsubhf{forecastHour:00}.grib2" +
               "&var_REFC=on&lev_entire_atmosphere=on&subregion=" +
               $"&leftlon={bounds.West.ToString(culture)}&rightlon={bounds.East.ToString(culture)}" +
               $"&toplat={bounds.North.ToString(culture)}&bottomlat={bounds.South.ToString(culture)}";
    }

    private static IReadOnlyList<HrrrRadarFrame> Decode(byte[] bytes, RadarBounds bounds)
    {
        PatchLambertGridTemplate(bytes);
        var file = Grib2Parser.ParseFile(bytes);
        return file.Fields
            .Where(field => field.ParameterName.Contains("reflectivity", StringComparison.OrdinalIgnoreCase))
            .Select(field => new HrrrRadarFrame(
                new DateTimeOffset(field.ReferenceTime, TimeSpan.Zero).AddMinutes(field.ForecastTime),
                RenderDataUri(field.Values, field.Grid.Ni, field.Grid.Nj),
                [[bounds.South, bounds.West], [bounds.North, bounds.East]]))
            .ToList();
    }

    // GribSharp 1.0.16 decodes HRRR's data packing but rejects grid template 3.30.
    // The renderer uses the requested geographic bounds, so substituting template 3.0 lets the
    // library decode values while deliberately ignoring its synthetic grid coordinates.
    private static void PatchLambertGridTemplate(byte[] bytes)
    {
        for (var offset = 0; offset + 14 < bytes.Length; offset++)
        {
            if (bytes[offset + 4] != 3 || bytes[offset + 12] != 0 || bytes[offset + 13] != 30) continue;
            var length = (uint)(bytes[offset] << 24 | bytes[offset + 1] << 16 | bytes[offset + 2] << 8 | bytes[offset + 3]);
            if (length is >= 70 and <= 100) bytes[offset + 13] = 0;
        }
    }

    private static string RenderDataUri(float[] values, int width, int height)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        var stride = Math.Abs(data.Stride);
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            var sourceRowOffset = (height - y - 1) * width;
            var targetRowOffset = y * stride;
            for (var x = 0; x < width; x++)
            {
                var value = values[sourceRowOffset + x];
                if (float.IsNaN(value) || value < 5) continue;
                var color = ReflectivityColor(value);
                var target = targetRowOffset + x * 4;
                pixels[target] = color.B;
                pixels[target + 1] = color.G;
                pixels[target + 2] = color.R;
                pixels[target + 3] = color.A;
            }
        }
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        bitmap.UnlockBits(data);
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return "data:image/png;base64," + Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static Color ReflectivityColor(float dbz)
    {
        var alpha = (byte)Math.Clamp(125 + (dbz - 5) * 2.4, 125, 230);
        if (dbz < 10) return Color.FromArgb(alpha, 4, 233, 231);
        if (dbz < 15) return Color.FromArgb(alpha, 1, 160, 246);
        if (dbz < 20) return Color.FromArgb(alpha, 0, 0, 246);
        if (dbz < 25) return Color.FromArgb(alpha, 0, 255, 0);
        if (dbz < 30) return Color.FromArgb(alpha, 0, 200, 0);
        if (dbz < 35) return Color.FromArgb(alpha, 0, 144, 0);
        if (dbz < 40) return Color.FromArgb(alpha, 255, 255, 0);
        if (dbz < 45) return Color.FromArgb(alpha, 231, 192, 0);
        if (dbz < 50) return Color.FromArgb(alpha, 255, 144, 0);
        if (dbz < 55) return Color.FromArgb(alpha, 255, 0, 0);
        if (dbz < 60) return Color.FromArgb(alpha, 214, 0, 0);
        if (dbz < 65) return Color.FromArgb(alpha, 192, 0, 0);
        if (dbz < 70) return Color.FromArgb(alpha, 255, 0, 255);
        return Color.FromArgb(alpha, 153, 85, 201);
    }

    private static RadarBounds GetBounds(double latitude, double longitude) => new(
        Math.Max(21, latitude - 3.25), Math.Min(52, latitude + 3.25),
        Math.Max(-135, longitude - 4.75), Math.Min(-60, longitude + 4.75));

    private readonly record struct RadarBounds(double South, double North, double West, double East);
    private sealed record CycleProbe(DateTimeOffset Cycle, byte[] FirstHour);
    private sealed record CacheEntry(DateTimeOffset SavedAt, IReadOnlyList<HrrrRadarFrame> Frames);

    private static void WriteDiagnostic(string message)
    {
        _ = Task.Run(() =>
        {
            try
            {
                var folder = AppIdentity.DataRoot;
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "hrrr-radar-status.txt"), $"{DateTimeOffset.Now:O}\n{message}");
            }
            catch { }
        });
    }
}
