namespace Island.Core.Status;

public enum BatteryEvent
{
    None,

    /// <summary>Подключили зарядку.</summary>
    PluggedIn,

    /// <summary>Заряд опустился до порога «мало».</summary>
    Low,

    /// <summary>Заряд опустился до 10% — ноутбук скоро выключится.</summary>
    Critical,

    /// <summary>Заряд дошёл до порога «заряжено».</summary>
    Charged
}

/// <summary>
/// Следит за батареей и решает, о чём стоит сказать: мало заряда, совсем мало, зарядка
/// подключена, зарядилась. О каждом пороге сообщает один раз, пока заряд не уйдёт от него.
/// </summary>
public sealed class BatteryWatch
{
    public const int CriticalLevel = 10;

    private bool _seen;
    private bool _charging;
    private bool _lowSaid;
    private bool _criticalSaid;
    private bool _chargedSaid;

    /// <summary>Порог «мало заряда», проценты.</summary>
    public int LowLevel { get; set; } = 20;

    /// <summary>Порог «заряжено», проценты. 80 — чтобы снимать с зарядки раньше и беречь батарею.</summary>
    public int ChargedLevel { get; set; } = 100;

    /// <param name="charging">Питание от сети.</param>
    public BatteryEvent Update(bool hasBattery, int percent, bool charging)
    {
        if (!hasBattery)
        {
            _seen = false;
            return BatteryEvent.None;
        }

        var first = !_seen;
        var plugged = !first && charging && !_charging;
        _seen = true;
        _charging = charging;

        if (charging)
        {
            _lowSaid = false;
            _criticalSaid = false;
            if (percent < ChargedLevel - 2)
                _chargedSaid = false;

            // Запустились уже заряженными — молчим: событие «зарядилась» было до нас.
            if (first && percent >= ChargedLevel)
                _chargedSaid = true;

            if (percent >= ChargedLevel && !_chargedSaid)
            {
                _chargedSaid = true;
                return BatteryEvent.Charged;
            }

            return plugged ? BatteryEvent.PluggedIn : BatteryEvent.None;
        }

        _chargedSaid = false;
        if (percent > LowLevel + 2)
            _lowSaid = false;
        if (percent > CriticalLevel + 2)
            _criticalSaid = false;

        if (percent <= CriticalLevel && !_criticalSaid)
        {
            _criticalSaid = true;
            _lowSaid = true;
            return BatteryEvent.Critical;
        }

        if (percent <= LowLevel && !_lowSaid)
        {
            _lowSaid = true;
            return BatteryEvent.Low;
        }

        return BatteryEvent.None;
    }
}
