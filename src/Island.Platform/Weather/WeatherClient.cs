using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace Island.Platform.Weather;

public sealed record WeatherHour(DateTime Time, double Temperature, int Code, bool IsDay);

public sealed record WeatherDay(DateTime Date, int Code, double Min, double Max);

public sealed record WeatherReport(
    string Place,
    double Temperature,
    double FeelsLike,
    int Code,
    bool IsDay,
    double WindSpeed,
    int Humidity,
    IReadOnlyList<WeatherHour> Hours,
    IReadOnlyList<WeatherDay> Days,
    DateTime Fetched)
{
    public string Summary => $"{Sign(Temperature)}°  {Describe(Code)}";

    public static string Sign(double value)
    {
        var rounded = (int)Math.Round(value);
        return rounded > 0 ? "+" + rounded : rounded.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Коды погоды ВМО, которые отдаёт Open-Meteo.</summary>
    public static string Describe(int code) => code switch
    {
        0 => "ясно",
        1 => "почти ясно",
        2 => "переменная облачность",
        3 => "пасмурно",
        45 or 48 => "туман",
        51 or 53 or 55 => "морось",
        56 or 57 => "ледяная морось",
        61 => "небольшой дождь",
        63 => "дождь",
        65 => "сильный дождь",
        66 or 67 => "ледяной дождь",
        71 => "небольшой снег",
        73 => "снег",
        75 => "сильный снег",
        77 => "снежная крупа",
        80 or 81 => "ливень",
        82 => "сильный ливень",
        85 or 86 => "снегопад",
        95 => "гроза",
        96 or 99 => "гроза с градом",
        _ => "облачно"
    };

    /// <summary>Вид значка: clear, partly, cloudy, fog, drizzle, rain, snow, storm.</summary>
    public static string Icon(int code) => code switch
    {
        0 or 1 => "clear",
        2 => "partly",
        3 => "cloudy",
        45 or 48 => "fog",
        51 or 53 or 55 or 56 or 57 => "drizzle",
        61 or 63 or 65 or 66 or 67 or 80 or 81 or 82 => "rain",
        71 or 73 or 75 or 77 or 85 or 86 => "snow",
        95 or 96 or 99 => "storm",
        _ => "cloudy"
    };
}

/// <summary>Погода из Open-Meteo: бесплатно и без ключа. Город переводится в координаты их же геокодером.</summary>
public sealed class WeatherClient
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private string _geoPlace = "";
    private (double Latitude, double Longitude, string Name)? _geo;

    public async Task<WeatherReport?> LoadAsync(string place, bool fahrenheit = false)
    {
        if (string.IsNullOrWhiteSpace(place))
            return null;

        place = place.Trim();
        if (_geo is null || !_geoPlace.Equals(place, StringComparison.OrdinalIgnoreCase))
        {
            var geoUrl = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(place)}&count=1&language=ru";
            using var geo = JsonDocument.Parse(await _http.GetStringAsync(geoUrl));
            if (!geo.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                return null;

            var first = results[0];
            _geo = (first.GetProperty("latitude").GetDouble(), first.GetProperty("longitude").GetDouble(), first.GetProperty("name").GetString() ?? place);
            _geoPlace = place;
        }

        var (latitude, longitude, name) = _geo.Value;
        var unit = fahrenheit ? "&temperature_unit=fahrenheit" : "";
        var url =
            "https://api.open-meteo.com/v1/forecast" +
            $"?latitude={latitude.ToString(CultureInfo.InvariantCulture)}&longitude={longitude.ToString(CultureInfo.InvariantCulture)}" +
            "&current=temperature_2m,apparent_temperature,weather_code,is_day,wind_speed_10m,relative_humidity_2m" +
            "&hourly=temperature_2m,weather_code,is_day" +
            "&daily=weather_code,temperature_2m_max,temperature_2m_min" +
            "&wind_speed_unit=ms&timezone=auto&forecast_days=6" + unit;

        using var forecast = JsonDocument.Parse(await _http.GetStringAsync(url));
        var root = forecast.RootElement;
        var current = root.GetProperty("current");
        var currentTime = DateTime.Parse(current.GetProperty("time").GetString()!, CultureInfo.InvariantCulture);

        var hours = new List<WeatherHour>();
        var hourly = root.GetProperty("hourly");
        var times = hourly.GetProperty("time");
        var temperatures = hourly.GetProperty("temperature_2m");
        var codes = hourly.GetProperty("weather_code");
        var days = hourly.GetProperty("is_day");
        for (var i = 0; i < times.GetArrayLength() && hours.Count < 12; i++)
        {
            var time = DateTime.Parse(times[i].GetString()!, CultureInfo.InvariantCulture);
            if (time <= currentTime || temperatures[i].ValueKind != JsonValueKind.Number)
                continue;
            hours.Add(new WeatherHour(time, temperatures[i].GetDouble(), codes[i].GetInt32(), days[i].GetInt32() == 1));
        }

        var daily = root.GetProperty("daily");
        var dates = daily.GetProperty("time");
        var dayCodes = daily.GetProperty("weather_code");
        var min = daily.GetProperty("temperature_2m_min");
        var max = daily.GetProperty("temperature_2m_max");
        var list = new List<WeatherDay>();
        for (var i = 0; i < dates.GetArrayLength(); i++)
        {
            if (min[i].ValueKind != JsonValueKind.Number)
                continue;
            list.Add(new WeatherDay(
                DateTime.Parse(dates[i].GetString()!, CultureInfo.InvariantCulture),
                dayCodes[i].GetInt32(),
                min[i].GetDouble(),
                max[i].GetDouble()));
        }

        return new WeatherReport(
            name,
            current.GetProperty("temperature_2m").GetDouble(),
            current.GetProperty("apparent_temperature").GetDouble(),
            current.GetProperty("weather_code").GetInt32(),
            current.GetProperty("is_day").GetInt32() == 1,
            current.GetProperty("wind_speed_10m").GetDouble(),
            (int)Math.Round(current.GetProperty("relative_humidity_2m").GetDouble()),
            hours,
            list,
            DateTime.Now);
    }
}
