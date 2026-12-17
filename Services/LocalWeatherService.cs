using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Windows.Threading;
using MyNotch.Models;
using Windows.Devices.Geolocation;

namespace MyNotch.Services;

/// <summary>
/// Loads a coarse local area and current weather only while the Status tab is open.
/// Coordinates are kept in memory and are sent to the reverse-geocoding and weather services.
/// </summary>
public sealed class LocalWeatherService : IDisposable
{
    private static readonly HttpClient Http = CreateHttpClient();
    private readonly Dispatcher _dispatcher;
    private readonly SystemStatusService _statusService;
    private readonly DispatcherTimer _refreshTimer;
    private GeolocationAccessStatus? _accessStatus;
    private bool _refreshInProgress;
    private bool _isActive;
    private bool _disposed;

    public LocalWeatherService(Dispatcher dispatcher, SystemStatusService statusService)
    {
        _dispatcher = dispatcher;
        _statusService = statusService;
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMinutes(30)
        };
        _refreshTimer.Tick += (_, _) => _ = RefreshAsync();
    }

    public void SetActive(bool active)
    {
        if (_disposed) return;
        if (_isActive == active) return;
        _isActive = active;

        if (active)
        {
            if (_accessStatus == GeolocationAccessStatus.Allowed)
            {
                _refreshTimer.Start();
                _ = RefreshAsync();
            }
            else if (_accessStatus is null)
            {
                _ = CheckPermissionAndLoadAsync();
            }
            else
            {
                _statusService.UpdateLocalConditions("Location is off", null, null, "Enable location", null, null, "Off");
            }
        }
        else
        {
            _refreshTimer.Stop();
        }
    }

    private async Task CheckPermissionAndLoadAsync()
    {
        if (_disposed) return;
        try
        {
            _accessStatus = await Geolocator.RequestAccessAsync();
            if (_disposed || !_isActive) return;

            if (_accessStatus == GeolocationAccessStatus.Allowed)
            {
                if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
                await RefreshAsync();
            }
            else
            {
                await PublishAsync("Location is off", null, null, "Enable location", null, null, "Off");
            }
        }
        catch
        {
            if (!_disposed && _isActive)
            {
                await PublishAsync("Location is off", null, null, "Enable location", null, null, "Off");
            }
        }
    }

    public async Task<string> RequestAccessAndRefreshAsync()
    {
        if (_disposed) return "Local weather is unavailable.";

        try
        {
            _accessStatus = await Geolocator.RequestAccessAsync();
            if (_accessStatus != GeolocationAccessStatus.Allowed)
            {
                await PublishAsync("Location is off", null, null, "Enable location", null, null, "Off");
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:privacy-location")
                    {
                        UseShellExecute = true
                    });
                }
                catch { }
                return "Windows location access is off. Enable it in Windows Settings, then try again.";
            }

            if (_isActive)
            {
                if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
            }
            _ = RefreshAsync();
            return "Location enabled. Loading your area and current weather.";
        }
        catch
        {
            return "Could not request Windows location access. Check Windows Location settings and try again.";
        }
    }

    private async Task RefreshAsync()
    {
        if (_disposed || _refreshInProgress) return;
        _refreshInProgress = true;
        string area = "Location unavailable";

        try
        {
            if (_accessStatus != GeolocationAccessStatus.Allowed)
            {
                await PublishAsync("Location is off", null, null, "Enable location", null, null, "Off");
                return;
            }

            var locator = new Geolocator { DesiredAccuracyInMeters = 5000 };
            Geoposition position = await locator.GetGeopositionAsync(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(15));
            double latitude = position.Coordinate.Point.Position.Latitude;
            double longitude = position.Coordinate.Point.Position.Longitude;
            area = await ResolveAreaAsync(latitude, longitude);
            await PublishAsync(area, null, null, "Loading local weather", null, null, "Allowed");

            var weather = await ReadWeatherAsync(latitude, longitude);
            string summary = weather.Code is int code ? DescribeWeather(code) : "Weather unavailable";
            await PublishAsync(area, weather.Temperature, weather.Code, summary, weather.High, weather.Low, "Allowed");
        }
        catch
        {
            if (!_disposed)
                await PublishAsync(area, null, null, "Local weather unavailable", null, null, "Unavailable");
        }
        finally
        {
            _refreshInProgress = false;
        }
    }

    private async Task<string> ResolveAreaAsync(double latitude, double longitude)
    {
        string lat = latitude.ToString("F3", CultureInfo.InvariantCulture);
        string lon = longitude.ToString("F3", CultureInfo.InvariantCulture);
        string uri = $"https://nominatim.openstreetmap.org/reverse?format=jsonv2&zoom=10&addressdetails=1&lat={lat}&lon={lon}";
        using HttpResponseMessage response = await Http.GetAsync(uri);
        response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (!document.RootElement.TryGetProperty("address", out JsonElement address)) return "Local area";

        foreach (string key in new[] { "city", "town", "village", "municipality", "suburb", "county", "state" })
        {
            if (address.TryGetProperty(key, out JsonElement value) && value.GetString() is string name && !string.IsNullOrWhiteSpace(name))
                return name;
        }

        return "Local area";
    }

    private async Task<(float? Temperature, int? Code, float? High, float? Low)> ReadWeatherAsync(double latitude, double longitude)
    {
        string lat = latitude.ToString("F3", CultureInfo.InvariantCulture);
        string lon = longitude.ToString("F3", CultureInfo.InvariantCulture);
        string uri = $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&current=temperature_2m,weather_code&daily=temperature_2m_max,temperature_2m_min&forecast_days=1&temperature_unit=celsius&timezone=auto";
        using HttpResponseMessage response = await Http.GetAsync(uri);
        response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (!document.RootElement.TryGetProperty("current", out JsonElement current)) return (null, null, null, null);

        float? temperature = current.TryGetProperty("temperature_2m", out JsonElement temp) && temp.TryGetSingle(out float value)
            ? value
            : null;
        int? code = current.TryGetProperty("weather_code", out JsonElement weather) && weather.TryGetInt32(out int weatherCode)
            ? weatherCode
            : null;

        float? high = null;
        float? low = null;
        if (document.RootElement.TryGetProperty("daily", out JsonElement daily))
        {
            if (daily.TryGetProperty("temperature_2m_max", out JsonElement maxArr) &&
                maxArr.ValueKind == JsonValueKind.Array && maxArr.GetArrayLength() > 0 &&
                maxArr[0].TryGetSingle(out float hiVal))
            {
                high = hiVal;
            }
            if (daily.TryGetProperty("temperature_2m_min", out JsonElement minArr) &&
                minArr.ValueKind == JsonValueKind.Array && minArr.GetArrayLength() > 0 &&
                minArr[0].TryGetSingle(out float loVal))
            {
                low = loVal;
            }
        }
        return (temperature, code, high, low);
    }

    private static string DescribeWeather(int code) => code switch
    {
        0 => "Clear sky",
        1 => "Mostly clear",
        2 => "Partly cloudy",
        3 => "Overcast",
        45 or 48 => "Foggy",
        51 or 53 or 55 or 56 or 57 => "Drizzle",
        61 or 63 or 65 or 66 or 67 => "Rain",
        71 or 73 or 75 or 77 => "Snow",
        80 or 81 or 82 => "Rain showers",
        85 or 86 => "Snow showers",
        95 or 96 or 99 => "Thunderstorm",
        _ => "Current conditions"
    };

    private async Task PublishAsync(string area, float? temperature, int? code, string summary, float? high = null, float? low = null, string? locationStatus = null)
    {
        await _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
                _statusService.UpdateLocalConditions(area, temperature, code, summary, high, low, locationStatus);
        });
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("MyNotch", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refreshTimer.Stop();
    }
}
