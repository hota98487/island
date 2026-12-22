using Island.Core.Localization;

namespace Island.Core.Focus;

/// <summary>
/// Профиль фокуса: набор временных переопределений поверх основных настроек острова
/// («Обычный», «Работа», «Созвон», «Игры», «Презентация»).
/// <see langword="null"/> в поле означает «оставить основную настройку без изменений».
/// </summary>
public sealed record FocusProfile(
    string Id,
    string NameRu,
    string NameEn,
    string HintRu,
    string HintEn,
    bool? FocusMode = null,
    bool? KeepAwake = null,
    bool PauseMediaOnEnter = false,
    bool? ShowNotifications = null,
    bool? ShowPillStats = null,
    bool? HideInFullscreen = null)
{
    public string Name => Strings.T(NameRu, NameEn);

    public string Hint => Strings.T(HintRu, HintEn);
}

/// <summary>Встроенные профили фокуса и поиск профиля по идентификатору.</summary>
public static class FocusProfiles
{
    public const string DefaultId = "default";
    public const string WorkId = "work";
    public const string MeetingId = "meeting";
    public const string GamingId = "gaming";
    public const string PresentationId = "presentation";

    public static readonly FocusProfile Default = new(
        DefaultId,
        "Обычный", "Default",
        "Все настройки острова работают как обычно",
        "Use standard island settings");

    public static readonly FocusProfile Work = new(
        WorkId,
        "Работа", "Work",
        "Режим «Не беспокоить», тихие уведомления, экран не гаснет",
        "Focus mode on, notifications muted, keep awake",
        FocusMode: true,
        KeepAwake: true,
        PauseMediaOnEnter: false,
        ShowNotifications: false,
        ShowPillStats: false);

    public static readonly FocusProfile Meeting = new(
        MeetingId,
        "Созвон", "Meeting",
        "Пауза музыки при входе, без отвлекающих уведомлений, экран не засыпает",
        "Pause media on enter, mute notifications, keep display awake",
        FocusMode: true,
        KeepAwake: true,
        PauseMediaOnEnter: true,
        ShowNotifications: false,
        ShowPillStats: false);

    public static readonly FocusProfile Gaming = new(
        GamingId,
        "Игры", "Gaming",
        "Прятать в полноэкранном режиме, не отвлекать уведомлениями, CPU/RAM в пилюле",
        "Hide in fullscreen, mute notifications, show CPU/RAM in pill",
        FocusMode: true,
        KeepAwake: false,
        PauseMediaOnEnter: false,
        ShowNotifications: false,
        ShowPillStats: true,
        HideInFullscreen: true);

    public static readonly FocusProfile Presentation = new(
        PresentationId,
        "Презентация", "Presentation",
        "Полная тишина, музыка на паузе, экран не гаснет",
        "Complete silence, pause media, keep display awake",
        FocusMode: true,
        KeepAwake: true,
        PauseMediaOnEnter: true,
        ShowNotifications: false,
        ShowPillStats: false);

    public static readonly IReadOnlyList<FocusProfile> All = [Default, Work, Meeting, Gaming, Presentation];

    public static FocusProfile Get(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Default;

        var key = id.Trim();
        for (var i = 0; i < All.Count; i++)
        {
            if (All[i].Id.Equals(key, StringComparison.OrdinalIgnoreCase))
                return All[i];
        }

        return Default;
    }

    public static bool IsKnown(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        var key = id.Trim();
        for (var i = 0; i < All.Count; i++)
        {
            if (All[i].Id.Equals(key, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
