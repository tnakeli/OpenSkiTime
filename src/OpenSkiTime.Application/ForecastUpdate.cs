using System.Globalization;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public interface IWeatherService
{
    Task<IReadOnlyList<WeatherPlace>> SearchAsync(string location, CancellationToken ct = default);
    Task<IReadOnlyList<WeatherHour>> BrowseAsync(WeatherPlace place, DateOnly forecastDate, DateTimeOffset retrievedAt, CancellationToken ct = default);
}

/// <summary>A forecast can fill an unspecified temperature. It can never replace an operator measurement.</summary>
public sealed record ForecastUpdate(string Conditions, string Temperature, bool FillAir, string Source)
{
    private const string Prefix = "Open-Meteo forecast · ";
    private const string FilledMarker = " · filled air place unspecified";

    public static string TemperatureIn(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.StartsWith(Prefix, StringComparison.Ordinal)
            ? source.Split(" · ").FirstOrDefault(x => x.EndsWith(" °C", StringComparison.Ordinal))?[..^3] ?? "" : "";
    }

    public static string ManualSource(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.EndsWith(FilledMarker, StringComparison.Ordinal) ? source[..^FilledMarker.Length] : source;
    }

    public static ForecastUpdate Prepare(WeatherHour hour, string conditions, string air, string source)
    {
        ArgumentNullException.ThrowIfNull(hour);
        ArgumentNullException.ThrowIfNull(air);
        ArgumentNullException.ThrowIfNull(source);
        if (hour.Temperature is < -100 or > 100 || string.IsNullOrWhiteSpace(hour.Timezone) || hour.Timezone.Length > 100 ||
            hour.Timezone.Any(char.IsControl) || hour.Timezone.Contains(" · ", StringComparison.Ordinal))
        { throw new DomainValidationException("The forecast temperature or timezone is invalid."); }
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        var forecastOwned = source.EndsWith(FilledMarker, StringComparison.Ordinal) &&
            decimal.TryParse(air.Replace(',', '.'), style, CultureInfo.InvariantCulture, out var saved) &&
            decimal.TryParse(TemperatureIn(source), style, CultureInfo.InvariantCulture, out var forecast) && saved == forecast;
        var fill = string.IsNullOrWhiteSpace(air) || forecastOwned;
        var temperature = hour.Temperature?.ToString("0.0", CultureInfo.InvariantCulture) ?? "unavailable";
        var description = string.Create(CultureInfo.InvariantCulture,
            $"{Prefix}{hour.LocalTime:yyyy-MM-dd HH:mm} {hour.Timezone} · {temperature} °C · retrieved {hour.RetrievedAt.ToUniversalTime():yyyy-MM-dd HH:mm} UTC");
        return new(string.IsNullOrWhiteSpace(conditions) ? hour.Conditions : conditions, temperature, fill,
            description + (fill && hour.Temperature is not null ? FilledMarker : ""));
    }

    public static RaceWeather Apply(WeatherHour hour, RaceWeather saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var update = Prepare(hour, saved.Conditions, saved.UnlocatedTemperature?.ToString(CultureInfo.InvariantCulture) ?? "", saved.Source);
        return saved with
        {
            Conditions = update.Conditions, Source = update.Source,
            UnlocatedTemperature = !update.FillAir ? saved.UnlocatedTemperature :
                hour.Temperature is null ? null : decimal.Parse(update.Temperature, CultureInfo.InvariantCulture)
        };
    }
}
