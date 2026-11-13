namespace Island.Core.Activities;

/// <summary>
/// Источник живого события. Реализации (музыка, загрузки, VPN) живут в платформе
/// и регистрируются в <see cref="ActivityHub"/>. Вызовы и события — с потока UI.
/// </summary>
public interface IActivitySource
{
    string Id { get; }

    ActivityModel? Current { get; }

    event EventHandler? Changed;
}
