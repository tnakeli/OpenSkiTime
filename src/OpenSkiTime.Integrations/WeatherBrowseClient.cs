using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Integrations;

public sealed class WeatherBrowseClient(HttpClient client) : IWeatherService
{
    private sealed record Places(WeatherPlace[]? Results);
    private sealed record Forecast(string Timezone, Hours? Hourly);
    private sealed record Hours(string[] Time, [property: JsonPropertyName("temperature_2m")] decimal?[] Temperature,
        [property: JsonPropertyName("weather_code")] int?[] Code);

    public async Task<IReadOnlyList<WeatherPlace>> SearchAsync(string location, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(location)) { throw new DomainValidationException("Enter a location to browse weather."); }
        var url = "https://geocoding-api.open-meteo.com/v1/search?count=10&language=en&format=json&name=" + Uri.EscapeDataString(location.Trim());
        var result = await client.GetFromJsonAsync<Places>(url, ct);
        return result?.Results ?? [];
    }

    public async Task<IReadOnlyList<WeatherHour>> BrowseAsync(WeatherPlace place, DateOnly forecastDate, DateTimeOffset retrievedAt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(place);
        var url = string.Create(CultureInfo.InvariantCulture,
            $"https://api.open-meteo.com/v1/forecast?latitude={place.Latitude}&longitude={place.Longitude}&hourly=temperature_2m,weather_code&timezone=auto&forecast_days=16");
        var forecast = await client.GetFromJsonAsync<Forecast>(url, ct);
        if (forecast?.Hourly is not { } hourly || hourly.Time.Length != hourly.Temperature.Length || hourly.Time.Length != hourly.Code.Length)
        { throw new DomainValidationException("Weather service returned incomplete hourly data."); }
        var hours = new List<WeatherHour>();
        for (var i = 0; i < hourly.Time.Length; i++)
        {
            if (!DateTime.TryParseExact(hourly.Time[i], "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            { throw new DomainValidationException("Weather service returned an invalid local time."); }
            if (DateOnly.FromDateTime(time) == forecastDate)
            { hours.Add(new(time, forecast.Timezone, hourly.Temperature[i], hourly.Code[i], url, retrievedAt)); }
        }
        if (hours.Count == 0) { throw new DomainValidationException("The date is outside the available forecast. Enter weather manually."); }
        return hours;
    }
}
