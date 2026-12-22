using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Island.Platform.Native;
using NAudio.CoreAudioApi;

namespace Island.Platform.Audio;

/// <summary>Программа, которая выводит звук. Несколько процессов одной программы (вкладки браузера) — одна строка.</summary>
/// <param name="Key">Путь к программе либо «system» для системных звуков.</param>
/// <param name="ProcessIds">Все процессы программы, у которых есть звуковая сессия. 0 — системные звуки.</param>
/// <param name="Playing">Сейчас из программы действительно идёт звук.</param>
/// <param name="Peak">Текущий пиковый уровень сигнала программы (0..1) для живого индикатора в микшере.</param>
public sealed record AppAudio(string Key, IReadOnlyList<uint> ProcessIds, string Name, string? ExePath, float Volume, bool Muted, bool Playing, float Peak = 0f);

/// <summary>
/// Громкость отдельных программ — то же, что «Микшер громкости» Windows. Звуковые сессии
/// берутся у устройства вывода по умолчанию. Вызывать с фонового потока: COM-интерфейсы
/// звука лучше работают в MTA, а перечисление сессий занимает несколько миллисекунд.
/// </summary>
public static class AppVolumes
{
    private const string SystemKey = "system";
    private const int MaxCachedNames = 256;

    private static readonly FieldInfo? SessionEnumeratorComField =
        typeof(SessionCollection).GetField("audioSessionEnumerator", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    /// <summary>Последняя ошибка чтения сессий — для самопроверки.</summary>
    public static string? LastError { get; private set; }

    public static IReadOnlyList<AppAudio> List()
    {
        lock (AudioDevices.Gate)
            return ReadList();
    }

    private static IReadOnlyList<AppAudio> ReadList()
    {
        var groups = new Dictionary<string, (HashSet<uint> Pids, string Name, string? Path, float Volume, bool Muted, bool Playing, float Peak)>(StringComparer.OrdinalIgnoreCase);
        LastError = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var manager = device.AudioSessionManager;
            using var release = new Release(manager.Dispose);
            var sessions = manager.Sessions;
            try
            {
                var count = sessions.Count;
                for (var i = 0; i < count; i++)
                {
                    var session = sessions[i];
                    try
                    {
                        if (session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired)
                            continue;

                        var system = session.IsSystemSoundsSession;
                        var pid = system ? 0u : session.GetProcessID;
                        if (!system && (pid == 0 || pid == (uint)Environment.ProcessId))
                            continue;

                        var path = system ? null : ProcessPath(pid);
                        var key = system ? SystemKey : path ?? "pid:" + pid;
                        var volume = session.SimpleAudioVolume.Volume;
                        var muted = session.SimpleAudioVolume.Mute;
                        var active = session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive;
                        var peak = active ? Math.Clamp(session.AudioMeterInformation.MasterPeakValue, 0f, 1f) : 0f;
                        var playing = active && peak > 0.0005f;

                        if (groups.TryGetValue(key, out var group))
                        {
                            group.Pids.Add(pid);
                            groups[key] = (group.Pids, group.Name, group.Path, Math.Max(group.Volume, volume), group.Muted && muted, group.Playing || playing, Math.Max(group.Peak, peak));
                        }
                        else
                        {
                            var name = system ? "Системные звуки" : NameOf(pid, path, session.DisplayName);
                            groups[key] = ([pid], name, path, volume, muted, playing, peak);
                        }
                    }
                    catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException)
                    {
                        // Программа закрылась прямо во время перечисления.
                    }
                    finally
                    {
                        session.Dispose();
                    }
                }
            }
            finally
            {
                ReleaseSessions(sessions);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException or InvalidOperationException)
        {
            LastError = ex.GetType().Name + ": " + ex.Message;
            Debug.WriteLine(ex);
        }

        return groups
            .Select(pair => new AppAudio(pair.Key, pair.Value.Pids.ToList(), pair.Value.Name, pair.Value.Path, pair.Value.Volume, pair.Value.Muted, pair.Value.Playing, pair.Value.Peak))
            .OrderBy(app => app.Key == SystemKey)
            .ThenByDescending(app => app.Playing)
            .ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <param name="volume">0..1 — доля от общей громкости устройства, как в микшере Windows.</param>
    public static bool SetVolume(IReadOnlyCollection<uint> processIds, float volume)
    {
        var level = Math.Clamp(volume, 0f, 1f);
        return Apply(processIds, session => session.SimpleAudioVolume.Volume = level);
    }

    public static bool SetMute(IReadOnlyCollection<uint> processIds, bool mute)
    {
        return Apply(processIds, session => session.SimpleAudioVolume.Mute = mute);
    }

    private static bool Apply(IReadOnlyCollection<uint> processIds, Action<AudioSessionControl> change)
    {
        lock (AudioDevices.Gate)
            return ApplyCore(processIds, change);
    }

    private static bool ApplyCore(IReadOnlyCollection<uint> processIds, Action<AudioSessionControl> change)
    {
        if (processIds.Count == 0)
            return false;

        var pidSet = processIds as HashSet<uint> ?? new HashSet<uint>(processIds);
        var done = false;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var manager = device.AudioSessionManager;
            using var release = new Release(manager.Dispose);
            var sessions = manager.Sessions;
            try
            {
                var count = sessions.Count;
                for (var i = 0; i < count; i++)
                {
                    var session = sessions[i];
                    try
                    {
                        var pid = session.IsSystemSoundsSession ? 0u : session.GetProcessID;
                        if (!pidSet.Contains(pid))
                            continue;

                        change(session);
                        done = true;
                    }
                    catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException)
                    {
                    }
                    finally
                    {
                        session.Dispose();
                    }
                }
            }
            finally
            {
                ReleaseSessions(sessions);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException or InvalidOperationException)
        {
            Debug.WriteLine(ex);
        }

        return done;
    }

    /// <summary>Понятное имя программы: описание из её файла («Google Chrome»), иначе имя файла.</summary>
    public static string NameOf(uint pid, string? path, string? displayName = null)
    {
        if (!string.IsNullOrWhiteSpace(displayName) && !displayName.StartsWith('@'))
            return displayName.Trim();

        if (path is not null)
        {
            lock (Gate)
            {
                if (Names.TryGetValue(path, out var known))
                    return known;
            }

            var name = Path.GetFileNameWithoutExtension(path);
            try
            {
                var description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
                if (!string.IsNullOrEmpty(description) && description.Length <= 40)
                    name = description;
            }
            catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException)
            {
            }

            lock (Gate)
            {
                if (Names.Count >= MaxCachedNames)
                    Names.Clear();
                Names[path] = name;
            }

            return name;
        }

        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return "Программа " + pid;
        }
    }

    /// <summary>Полный путь к файлу процесса. Работает и для процессов, запущенных с правами администратора.</summary>
    public static string? ProcessPath(uint pid) => NativeMethods.QueryProcessPath(pid);

    private static void ReleaseSessions(SessionCollection sessions)
    {
        var com = SessionEnumeratorComField?.GetValue(sessions);
        if (com is not null && Marshal.IsComObject(com))
            Marshal.ReleaseComObject(com);
    }

    /// <summary>AudioSessionManager освобождает подписку на события методом Dispose, но IDisposable не реализует.</summary>
    private sealed class Release(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
}
