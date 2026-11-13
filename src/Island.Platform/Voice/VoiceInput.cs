using Windows.Globalization;
using Windows.Media.SpeechRecognition;

namespace Island.Platform.Voice;

/// <param name="Text">Распознанная фраза; пусто, если ничего не расслышано.</param>
/// <param name="Error">Понятное пользователю объяснение, почему распознавание не удалось.</param>
public sealed record VoiceResult(string Text, string? Error);

/// <summary>
/// Одна фраза с микрофона через распознавание речи Windows. Диктовка работает через
/// онлайн-службу Microsoft, поэтому в Windows должно быть включено
/// «Распознавание речи в сети» (Параметры → Конфиденциальность → Речь).
/// </summary>
public static class VoiceInput
{
    private const int PrivacyNotAccepted = unchecked((int)0x80045509);

    private static int _listening;

    public static bool IsListening => _listening == 1;

    public static async Task<VoiceResult> ListenAsync()
    {
        if (Interlocked.Exchange(ref _listening, 1) == 1)
            return new VoiceResult("", "Уже слушаю");

        try
        {
            using var recognizer = new SpeechRecognizer(PickLanguage());
            recognizer.Constraints.Add(new SpeechRecognitionTopicConstraint(SpeechRecognitionScenario.Dictation, "note"));
            recognizer.Timeouts.InitialSilenceTimeout = TimeSpan.FromSeconds(6);
            recognizer.Timeouts.EndSilenceTimeout = TimeSpan.FromSeconds(1.2);

            var compiled = await recognizer.CompileConstraintsAsync();
            if (compiled.Status != SpeechRecognitionResultStatus.Success)
                return new VoiceResult("", Explain(compiled.Status));

            var result = await recognizer.RecognizeAsync();
            return result.Status == SpeechRecognitionResultStatus.Success
                ? new VoiceResult((result.Text ?? "").Trim(), null)
                : new VoiceResult("", Explain(result.Status));
        }
        catch (Exception ex) when (ex.HResult == PrivacyNotAccepted)
        {
            return new VoiceResult("", "Включите «Распознавание речи в сети»: Параметры → Конфиденциальность → Речь");
        }
        catch (UnauthorizedAccessException)
        {
            return new VoiceResult("", "Windows не дала доступ к микрофону: Параметры → Конфиденциальность → Микрофон");
        }
        catch (Exception ex)
        {
            return new VoiceResult("", "Распознавание речи недоступно: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _listening, 0);
        }
    }

    /// <summary>Русский, если Windows умеет его распознавать; иначе язык речи системы.</summary>
    private static Language PickLanguage()
    {
        foreach (var language in SpeechRecognizer.SupportedTopicLanguages)
        {
            if (language.LanguageTag.StartsWith("ru", StringComparison.OrdinalIgnoreCase))
                return language;
        }

        return SpeechRecognizer.SystemSpeechLanguage;
    }

    private static string Explain(SpeechRecognitionResultStatus status) => status switch
    {
        SpeechRecognitionResultStatus.TimeoutExceeded => "Ничего не расслышал",
        SpeechRecognitionResultStatus.NetworkFailure => "Для распознавания речи нужен интернет",
        SpeechRecognitionResultStatus.MicrophoneUnavailable => "Микрофон недоступен",
        SpeechRecognitionResultStatus.AudioQualityFailure => "Слишком тихо или шумно",
        SpeechRecognitionResultStatus.TopicLanguageNotSupported => "Windows не умеет распознавать речь на этом языке",
        SpeechRecognitionResultStatus.UserCanceled => "Отменено",
        _ => "Не удалось распознать речь"
    };
}
