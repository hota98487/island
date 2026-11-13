namespace Island.Core.Status;

/// <summary>Снимок часов, батареи, раскладки и Caps Lock. Снимает слой платформы.</summary>
public sealed record SystemSnapshot(
    DateTime LocalTime,
    bool HasBattery,
    int BatteryPercent,
    bool IsCharging,
    string Layout,
    bool CapsLock);
