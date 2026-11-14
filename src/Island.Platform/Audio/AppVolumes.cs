using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.CoreAudioApi;

namespace Island.Platform.Audio;

/// <summary>Программа, которая выводит звук. Несколько процессов одной программы (вкладки браузера) — одна строка.</summary>
/// <param name="Key">Путь к программе либо «system» для системных звуков.</param>
/// <param name="ProcessIds">Все процессы программы, у которых есть звуковая сессия. 0 — системные звуки.</param>
/// <param name="Playing">Сейчас из программы действительно идёт звук.</param>
public sealed record AppAudio(string Key, IReadOnlyList<uint> ProcessIds, string Name, string? ExePath, float Volume, bool Muted, bool Playing);

/// <summary>
/// Громкость отдельных программ — то же, что «Микшер громкости» Windows. Звуковые сессии
/// берутся у устройства вывода по умолчанию. Вызывать с фонового потока: COM-интерфейсы
/// звука лучше работают в MTA, а перечисление сессий занимает несколько миллисекунд.
/// </summary>
public static class AppVolumes
{
    private const string SystemKey = "system";
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    /// <summary>Последняя ошибка чтения сессий — для самопроверки.</summary>
    public static string? LastError { get; private set; }

    public static IReadOnlyList<AppAudio> List()
    {
        lock (AudioDevices.Gate)
        {
            var list = ReadList();
            if (list.Count == 0 && LastError?.StartsWith(nameof(InvalidCastException), StringComparison.Ordinal) == true)
            {
                Thread.Sleep(60);
                list = ReadList();
            }

            return list;
        }
    }

    private static IReadOnlyList<AppAudio> ReadList()
    {
        var groups = new Dictionary<string, (List<uint> Pids, string Name, string? Path, float Volume, bool Muted, bool Playing)>(StringComparer.OrdinalIgnoreCase);
        LastError = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var manager = device.AudioSessionManager;
            using var release = new Release(manager.Dispose);
            var sessions = manager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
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
                    var playing = session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive
                                  && session.AudioMeterInformation.MasterPeakValue > 0.0005f;

                    if (groups.TryGetValue(key, out var group))
                    {
                        group.Pids.Add(pid);
                        groups[key] = (group.Pids, group.Name, group.Path, Math.Max(group.Volume, volume), group.Muted && muted, group.Playing || playing);
                    }
                    else
                    {
                        var name = system ? "Системные звуки" : NameOf(pid, path, session.DisplayName);
                        groups[key] = ([pid], name, path, volume, muted, playing);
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
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException or InvalidOperationException)
        {
            LastError = ex.GetType().Name + ": " + ex.Message;
            Debug.WriteLine(ex);
        }

        return groups
            .Select(pair => new AppAudio(pair.Key, pair.Value.Pids, pair.Value.Name, pair.Value.Path, pair.Value.Volume, pair.Value.Muted, pair.Value.Playing))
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
        var done = false;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var manager = device.AudioSessionManager;
            using var release = new Release(manager.Dispose);
            var sessions = manager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                try
                {
                    var pid = session.IsSystemSoundsSession ? 0u : session.GetProcessID;
                    if (!processIds.Contains(pid))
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
                Names[path] = name;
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
    public static string? ProcessPath(uint pid)
    {
        var handle = OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero)
            return null;

        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>AudioSessionManager освобождает подписку на события методом Dispose, но IDisposable не реализует.</summary>
    private sealed class Release(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
