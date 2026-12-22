using System.Globalization;
using System.Text.RegularExpressions;

namespace Island.Core.Commands;

public enum UnitKind
{
    Length,
    Mass,
    Temperature,
    Volume,
    Speed,
    Data,
    Time,
    Area,
    Bitrate,
    Currency
}

/// <summary>Единица измерения или валюта.</summary>
/// <param name="Label">Как единица подписывается в ответе: «км», «°C», «USD».</param>
/// <param name="Factor">Сколько базовых единиц рода в одной этой. У температуры и валют не используется.</param>
public sealed record Unit(UnitKind Kind, string Label, double Factor);

/// <summary>
/// Разобранная просьба пересчитать: «5 км в мили», «72 f в c», «100 usd в rub».
/// Для величин ответ считается сразу, для валют нужен курс — его даёт слой платформы.
/// </summary>
public sealed record ConversionRequest(double Amount, Unit From, Unit To)
{
    public bool IsCurrency => From.Kind == UnitKind.Currency;

    /// <summary>Пересчёт величины. Для валют — NaN: курс здесь неизвестен.</summary>
    public double Result => UnitConverter.Convert(Amount, From, To);

    /// <summary>Левая часть ответа: «5 км».</summary>
    public string Source => UnitConverter.Format(Amount) + UnitConverter.Suffix(From);

    /// <summary>Правая часть ответа для уже посчитанного значения: «3,1069 mi».</summary>
    public string Target(double value) => UnitConverter.Format(value) + UnitConverter.Suffix(To);
}

/// <summary>
/// Пересчёт длины, массы, температуры, объёма, скорости, объёма данных, времени, площади и валют.
/// Единицы понимаются по-русски и по-английски, в сокращениях и словами.
/// </summary>
public static partial class UnitConverter
{
    private const string Symbols = "$€£₽¥₸₴₺₹₩₪";

    private static readonly Dictionary<string, List<Unit>> Aliases = Build();

    /// <summary>Валюта, в которую пересчитывается сумма без указанной цели: «100 usd».</summary>
    public static string DefaultCurrency { get; set; } = "RUB";

    public static bool TryParse(string input, out ConversionRequest request) =>
        TryParse(input, DefaultCurrency, out request);

    public static bool TryParse(string input, string? homeCurrency, out ConversionRequest request)
    {
        request = null!;
        var text = input.Trim().ToLowerInvariant().Replace('ё', 'е').Replace('\u00A0', ' ');
        if (text.Length < 2)
            return false;

        var match = Pair().Match(text);
        if (match.Success)
        {
            if (!TryAmount(match.Groups["num"].Value, out var amount))
                return false;

            var symbol = match.Groups["sym"].Value;
            var from = match.Groups["from"].Value;
            if (symbol.Length > 0 && from.Length > 0)
                return false;

            return TryPair(amount, symbol.Length > 0 ? symbol : from, match.Groups["to"].Value, out request);
        }

        // «100 usd» и «$100» без цели — в основную валюту (но никогда валюту саму в себя).
        match = Single().Match(text);
        if (!match.Success || !TryAmount(match.Groups["num"].Value, out var sum))
            return false;

        var sign = match.Groups["sym"].Value;
        var name = match.Groups["from"].Value;
        if ((sign.Length > 0) == (name.Length > 0))
            return false;

        var source = Find(sign.Length > 0 ? sign : name).FirstOrDefault(unit => unit.Kind == UnitKind.Currency);
        if (source is null)
            return false;

        var home = NormalizeCurrency(homeCurrency);
        var target = source.Label == home
            ? home == "USD" ? "EUR" : home == "EUR" ? "RUB" : "USD"
            : home;
        request = new ConversionRequest(sum, source, new Unit(UnitKind.Currency, target, 1));
        return true;
    }

    /// <summary>
    /// Разбирает строку и сразу вычисляет результат: для физических величин без словаря курсов,
    /// для валют — по переданным курсам (ключ — код ISO, значение — единиц валюты за 1 базовую).
    /// </summary>
    public static (ConversionRequest Request, double Result)? TryConvert(
        string input,
        IReadOnlyDictionary<string, double>? rates,
        string? homeCurrency = null)
    {
        return TryConvert(input, rates, homeCurrency, out var request, out var value)
            ? (request, value)
            : null;
    }

    public static bool TryConvert(
        string input,
        IReadOnlyDictionary<string, double>? rates,
        string? homeCurrency,
        out ConversionRequest request,
        out double result)
    {
        result = double.NaN;
        if (!TryParse(input, homeCurrency, out request))
            return false;

        if (!request.IsCurrency)
        {
            result = request.Result;
            return double.IsFinite(result);
        }

        if (rates is null
            || !TryGetRate(rates, request.From.Label, out var fromRate)
            || !TryGetRate(rates, request.To.Label, out var toRate))
            return false;

        result = request.Amount / fromRate * toRate;
        return double.IsFinite(result);
    }

    private static bool TryGetRate(IReadOnlyDictionary<string, double> rates, string code, out double rate)
    {
        if ((rates.TryGetValue(code, out rate)
                || rates.TryGetValue(code.ToLowerInvariant(), out rate)
                || rates.TryGetValue(code.ToUpperInvariant(), out rate))
            && double.IsFinite(rate) && rate > 0)
            return true;

        rate = 0;
        return false;
    }

    private static string NormalizeCurrency(string? code)
    {
        var value = (code ?? DefaultCurrency).Trim().ToUpperInvariant();
        return value.Length == 3 && value.All(char.IsAsciiLetterUpper) ? value : "RUB";
    }

    public static double Convert(double amount, Unit from, Unit to)
    {
        if (from.Kind != to.Kind || from.Kind == UnitKind.Currency)
            return double.NaN;

        if (from.Kind != UnitKind.Temperature)
            return amount * from.Factor / to.Factor;

        var kelvin = from.Label switch
        {
            "°C" => amount + 273.15,
            "°F" => (amount - 32) * 5 / 9 + 273.15,
            _ => amount
        };
        return to.Label switch
        {
            "°C" => kelvin - 273.15,
            "°F" => (kelvin - 273.15) * 9 / 5 + 32,
            _ => kelvin
        };
    }

    /// <summary>Число для ответа: крупные — до сотых, мелкие — с нужным числом знаков.</summary>
    public static string Format(double value, bool grouped = true)
    {
        if (!double.IsFinite(value))
            return "—";

        var size = Math.Abs(value);
        var digits = size >= 1000 ? 2 : size >= 1 ? 4 : size >= 0.01 ? 6 : 10;
        var rounded = Math.Round(value, digits);
        if (rounded == 0)
            rounded = 0;
        return rounded.ToString((grouped ? "#,0." : "0.") + new string('#', digits), CultureInfo.CurrentCulture);
    }

    /// <summary>Подпись единицы после числа: градусы пишутся слитно, остальное через пробел.</summary>
    public static string Suffix(Unit unit) => unit.Label.StartsWith('°') ? unit.Label : " " + unit.Label;

    private static bool TryPair(double amount, string fromText, string toText, out ConversionRequest request)
    {
        request = null!;
        var from = Find(fromText);
        var to = Find(toText);

        foreach (var source in from)
        {
            if (to.FirstOrDefault(unit => unit.Kind == source.Kind) is not { } target)
                continue;

            request = new ConversionRequest(amount, source, target);
            return true;
        }

        // Код валюты, которого нет в словаре («dkk»), годится, если вторая сторона — точно валюта.
        var known = from.FirstOrDefault(unit => unit.Kind == UnitKind.Currency);
        var other = to.FirstOrDefault(unit => unit.Kind == UnitKind.Currency);
        if (known is not null && to.Count == 0 && Code().IsMatch(toText.Trim()))
            other = new Unit(UnitKind.Currency, toText.Trim().ToUpperInvariant(), 1);
        else if (other is not null && from.Count == 0 && Code().IsMatch(fromText.Trim()))
            known = new Unit(UnitKind.Currency, fromText.Trim().ToUpperInvariant(), 1);

        if (known is null || other is null)
            return false;

        request = new ConversionRequest(amount, known, other);
        return true;
    }

    private static List<Unit> Find(string name)
    {
        var key = Spaces().Replace(name.Trim().TrimEnd('.'), " ");
        return Aliases.TryGetValue(key, out var units) ? units : [];
    }

    private static bool TryAmount(string text, out double amount)
    {
        var clean = text.Replace(" ", "").Replace(',', '.');
        return double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out amount) && double.IsFinite(amount);
    }

    private static Dictionary<string, List<Unit>> Build()
    {
        var map = new Dictionary<string, List<Unit>>();

        void Add(UnitKind kind, string label, double factor, string names)
        {
            var unit = new Unit(kind, label, factor);
            foreach (var name in names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                // «_» в списке — пробел внутри названия: «кв_м», «км_в_час».
                var key = name.Replace('_', ' ');
                if (!map.TryGetValue(key, out var list))
                    map[key] = list = [];
                if (!list.Any(item => item.Kind == kind))
                    list.Add(unit);
            }
        }

        // Длина, база — метр.
        Add(UnitKind.Length, "мм", 0.001, "мм mm миллиметр миллиметра миллиметров миллиметры");
        Add(UnitKind.Length, "см", 0.01, "см cm сантиметр сантиметра сантиметров сантиметры");
        Add(UnitKind.Length, "дм", 0.1, "дм dm дециметр дециметра дециметров");
        Add(UnitKind.Length, "м", 1, "м m метр метра метров метры meter meters metre metres");
        Add(UnitKind.Length, "км", 1000, "км km километр километра километров километры kilometer kilometers");
        Add(UnitKind.Length, "in", 0.0254, "in inch inches дюйм дюйма дюймов дюймы \" ″");
        Add(UnitKind.Length, "ft", 0.3048, "ft foot feet фут фута футов футы '");
        Add(UnitKind.Length, "yd", 0.9144, "yd yard yards ярд ярда ярдов ярды");
        Add(UnitKind.Length, "mi", 1609.344, "mi mile miles миля мили миль милю");

        // Масса, база — килограмм.
        Add(UnitKind.Mass, "мг", 0.000001, "мг mg миллиграмм миллиграмма миллиграммов");
        Add(UnitKind.Mass, "г", 0.001, "г гр g грамм грамма граммов граммы gram grams");
        Add(UnitKind.Mass, "кг", 1, "кг kg килограмм килограмма килограммов килограммы кило kilogram kilograms");
        Add(UnitKind.Mass, "т", 1000, "т t тонна тонны тонн тонну ton tons tonne");
        Add(UnitKind.Mass, "oz", 0.028349523125, "oz ounce ounces унция унции унций унцию");
        Add(UnitKind.Mass, "lb", 0.45359237, "lb lbs pound pounds фунт фунта фунтов фунты");

        // Температура считается отдельно.
        Add(UnitKind.Temperature, "°C", 1, "c °c ц °ц цельсий цельсия celsius с °с");
        Add(UnitKind.Temperature, "°F", 1, "f °f ф °ф фаренгейт фаренгейта fahrenheit");
        Add(UnitKind.Temperature, "K", 1, "k к кельвин кельвина кельвинов kelvin");

        // Объём, база — литр.
        Add(UnitKind.Volume, "мл", 0.001, "мл ml миллилитр миллилитра миллилитров");
        Add(UnitKind.Volume, "л", 1, "л l литр литра литров литры liter liters litre litres");
        Add(UnitKind.Volume, "м³", 1000, "м3 м³ m3 m³ куб кубометр кубометра кубометров куб_м");
        Add(UnitKind.Volume, "gal", 3.785411784, "gal gallon gallons галлон галлона галлонов");
        Add(UnitKind.Volume, "pt", 0.473176473, "pt pint pints пинта пинты пинт");
        Add(UnitKind.Volume, "cup", 0.2365882365, "cup cups чашка чашки чашек");
        Add(UnitKind.Volume, "ст. л.", 0.01478676478, "tbsp стл ст.л ст._л столовая_ложка столовых_ложек столовые_ложки");
        Add(UnitKind.Volume, "ч. л.", 0.00492892159, "tsp чл ч.л ч._л чайная_ложка чайных_ложек чайные_ложки");

        // Скорость, база — метр в секунду.
        Add(UnitKind.Speed, "км/ч", 1 / 3.6, "км/ч кмч km/h kmh kph км_в_час");
        Add(UnitKind.Speed, "м/с", 1, "м/с m/s м_в_секунду");
        Add(UnitKind.Speed, "mph", 0.44704, "mph миль/ч миль_в_час mi/h");
        Add(UnitKind.Speed, "уз", 0.514444444, "уз узел узла узлов узлы kn knot knots");

        // Данные, база — байт. Приставки двоичные, как в Проводнике.
        Add(UnitKind.Data, "бит", 0.125, "бит бита битов bit bits");
        Add(UnitKind.Data, "кбит", 125, "кбит кбита кбитов kbit kbits");
        Add(UnitKind.Data, "Мбит", 125_000, "мбит мбита мбитов mbit mbits");
        Add(UnitKind.Data, "Гбит", 125_000_000, "гбит гбита гбитов gbit gbits");
        Add(UnitKind.Data, "Б", 1, "б байт байта байтов b byte bytes");
        Add(UnitKind.Data, "КБ", 1024, "кб kb килобайт килобайта килобайтов kib");
        Add(UnitKind.Data, "МБ", 1048576, "мб mb мегабайт мегабайта мегабайтов мег mib");
        Add(UnitKind.Data, "ГБ", 1073741824, "гб gb гигабайт гигабайта гигабайтов гиг гига gib");
        Add(UnitKind.Data, "ТБ", 1099511627776, "тб tb терабайт терабайта терабайтов tib");

        // Скорость передачи данных, база — бит в секунду.
        Add(UnitKind.Bitrate, "бит/с", 1, "бит/с бит/сек bps bit/s bits/s");
        Add(UnitKind.Bitrate, "кбит/с", 1_000, "кбит/с кбит/сек кбит kbps kbit/s kbit");
        Add(UnitKind.Bitrate, "Мбит/с", 1_000_000, "мбит/с мбит/сек мбит mbps mbit/s mbit");
        Add(UnitKind.Bitrate, "Гбит/с", 1_000_000_000, "гбит/с гбит/сек гбит gbps gbit/s gbit");
        Add(UnitKind.Bitrate, "Б/с", 8, "б/с байт/с байт/сек b/s bytes/s");
        Add(UnitKind.Bitrate, "КБ/с", 8 * 1024.0, "кб/с кбайт/с кбайт/сек kb/s kib/s");
        Add(UnitKind.Bitrate, "МБ/с", 8 * 1048576.0, "мб/с мбайт/с мбайт/сек mb/s mib/s");
        Add(UnitKind.Bitrate, "ГБ/с", 8 * 1073741824.0, "гб/с гбайт/с гбайт/сек gb/s gib/s");

        // Время, база — секунда.
        Add(UnitKind.Time, "мс", 0.001, "мс ms миллисекунда миллисекунды миллисекунд");
        Add(UnitKind.Time, "с", 1, "с сек s sec секунда секунды секунд секунду second seconds");
        Add(UnitKind.Time, "мин", 60, "мин м min m минута минуты минут минуту minute minutes");
        Add(UnitKind.Time, "ч", 3600, "ч час часа часов h hr hour hours");
        Add(UnitKind.Time, "дн", 86400, "д дн день дня дней сутки суток d day days");
        Add(UnitKind.Time, "нед", 604800, "нед неделя недели недель неделю w week weeks");
        Add(UnitKind.Time, "г.", 31557600, "год года лет y yr year years");

        // Площадь, база — квадратный метр.
        Add(UnitKind.Area, "см²", 0.0001, "см2 см² cm2 cm² кв_см кв._см");
        Add(UnitKind.Area, "м²", 1, "м2 м² m2 m² кв_м кв._м кв.м квадрат квадрата квадратов квадратный_метр квадратных_метров");
        Add(UnitKind.Area, "км²", 1000000, "км2 км² km2 km² кв_км кв._км");
        Add(UnitKind.Area, "га", 10000, "га ha гектар гектара гектаров hectare hectares");
        Add(UnitKind.Area, "сот.", 100, "сотка сотки соток сотку ар");
        Add(UnitKind.Area, "ac", 4046.8564224, "ac acre acres акр акра акров");
        Add(UnitKind.Area, "ft²", 0.09290304, "ft2 ft² sqft кв_фут кв._фут кв_фута кв_футов");

        // Валюты: курс берёт слой платформы, здесь только названия.
        Add(UnitKind.Currency, "USD", 1, "usd $ доллар доллара долларов доллары бакс бакса баксов dollar dollars");
        Add(UnitKind.Currency, "EUR", 1, "eur € евро euro euros");
        Add(UnitKind.Currency, "RUB", 1, "rub rur ₽ р руб рубль рубля рублей рубли ruble rubles");
        Add(UnitKind.Currency, "GBP", 1, "gbp £ фунт фунта фунтов фунты стерлинг стерлингов pound pounds");
        Add(UnitKind.Currency, "CNY", 1, "cny rmb юань юаня юаней юани yuan");
        Add(UnitKind.Currency, "JPY", 1, "jpy ¥ иена иены иен йена йены йен yen");
        Add(UnitKind.Currency, "KZT", 1, "kzt ₸ тенге");
        Add(UnitKind.Currency, "UAH", 1, "uah ₴ грн гривна гривны гривен гривну");
        Add(UnitKind.Currency, "BYN", 1, "byn белорусский_рубль белорусских_рублей");
        Add(UnitKind.Currency, "TRY", 1, "try ₺ лира лиры лир лиру lira");
        Add(UnitKind.Currency, "CHF", 1, "chf франк франка франков франки");
        Add(UnitKind.Currency, "AED", 1, "aed дирхам дирхама дирхамов дирхамы");
        Add(UnitKind.Currency, "GEL", 1, "gel лари");
        Add(UnitKind.Currency, "AMD", 1, "amd драм драма драмов драмы");
        Add(UnitKind.Currency, "INR", 1, "inr ₹ рупия рупии рупий рупию");
        Add(UnitKind.Currency, "KRW", 1, "krw ₩ вона воны вон");
        Add(UnitKind.Currency, "PLN", 1, "pln злотый злотых злотого");
        Add(UnitKind.Currency, "CZK", 1, "czk крона кроны крон крону");
        Add(UnitKind.Currency, "THB", 1, "thb бат бата батов баты");
        Add(UnitKind.Currency, "UZS", 1, "uzs сум сума сумов сумы");
        Add(UnitKind.Currency, "KGS", 1, "kgs сом сома сомов сомы");
        Add(UnitKind.Currency, "AZN", 1, "azn манат маната манатов манаты");
        Add(UnitKind.Currency, "CAD", 1, "cad");
        Add(UnitKind.Currency, "AUD", 1, "aud");
        Add(UnitKind.Currency, "ILS", 1, "ils ₪ шекель шекеля шекелей шекели");
        Add(UnitKind.Currency, "VND", 1, "vnd донг донга донгов донги");
        Add(UnitKind.Currency, "HKD", 1, "hkd");
        Add(UnitKind.Currency, "SGD", 1, "sgd");
        Add(UnitKind.Currency, "SEK", 1, "sek");
        Add(UnitKind.Currency, "NOK", 1, "nok");
        Add(UnitKind.Currency, "BRL", 1, "brl реал реала реалов реалы");
        Add(UnitKind.Currency, "MXN", 1, "mxn песо");
        Add(UnitKind.Currency, "EGP", 1, "egp");
        Add(UnitKind.Currency, "RSD", 1, "rsd динар динара динаров динары");
        return map;
    }

    [GeneratedRegex(@"^(?<sym>[" + Symbols + @"])?\s*(?<num>-?(?:\d{1,3}(?: \d{3})+|\d+)(?:[.,]\d+)?)\s*(?<from>[^\d\s].*?)?\s+(?:в|во|to|in|into|=|->|→)\s+(?<to>.+)$")]
    private static partial Regex Pair();

    [GeneratedRegex(@"^(?<sym>[" + Symbols + @"])?\s*(?<num>-?(?:\d{1,3}(?: \d{3})+|\d+)(?:[.,]\d+)?)\s*(?<from>[^\d\s].*)?$")]
    private static partial Regex Single();

    [GeneratedRegex(@"^[a-z]{3}$")]
    private static partial Regex Code();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
